using System.Globalization;
using System.Text;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.WinUI.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace AgentIsland.WinUI.Drawer;

// What the card holds: its sections, rows, columns and texts, in either style, and the inks they use.
internal sealed partial class HoverCard
{
    /// The room the all-agents card has: its 78% capped height on the screen, and its
    /// width beside the drawer. One character's card needs none.
    private static Size Room(Request request)
    {
        if (request.Sections.Count < 2) return default;
        var beside = request.CharacterRight
            ? request.Anchor.Left - Gap - request.Area.Left
            : request.Area.Right - request.Anchor.Right - Gap;
        return new Size(Math.Max(0, beside - HoverCardLayout.AreaMargin), HoverCardLayout.MaxCardHeight(request.Area.Height));
    }

    // The room the content was built for.
    private Size _room;

    // 正在构建的是 Pixel 卡时它的字号（量宽度之前就要套上像素字体），Classic 为 null。
    private double? _face;

    /// The card's sections, divided. The all-agents card stands in one
    /// column while it fits the screen's height; past it, its sections run
    /// down one column and on to the next, in as few columns as fit, cut so
    /// the tallest is as short as it can be, each column as wide as one
    /// character's card, with a divider between them. 全员卡的面板头和合计行横跨所有栏，不参与分栏。
    private void Build(Request request)
    {
        var pixel = request.Pixel;
        _body.Children.Clear();
        StopMarkers();
        _metricParts.Clear();
        _reduced = request.ReducedMotion;
        var size = PixelPlate.FontSize(FontScale(request.Scale));
        _face = pixel ? size : null;
        var states = new Dictionary<string, StatusTaskState>();
        var padding = pixel ? PixelPadding : PaperPadding;
        var column = (pixel ? PixelCardWidth : CardWidth) - padding.Left - padding.Right;
        var single = request.Sections.Count == 1;
        var sections = request.Sections.Select(section =>
        {
            var built = Section(section.Card, section.Swatch, pixel, single, column, states);
            if (pixel) ApplyPixelFace(built, size);
            return built;
        }).ToList();
        _rowStates = states;
        var head = request.Panel is { } panel && !single ? PanelHead(request, panel, column) : null;
        var foot = request.Panel?.Total is { } total && !single ? TokenLine(total, 0, column, pixel, "tokens:total", 0) : null;
        if (pixel)
        {
            if (head is not null) ApplyPixelFace(head, size);
            if (foot is not null) ApplyPixelFace(foot, size);
        }
        var room = Room(request);
        var chrome = 0.0;
        foreach (var extra in new UIElement?[] { head, foot })
        {
            if (extra is null) continue;
            extra.Measure(new Size(column, double.PositiveInfinity));
            chrome += extra.DesiredSize.Height + 2 * 10 + 1;
        }
        var columns = Columns(sections, column, pixel, new Size(room.Width, Math.Max(0, room.Height - chrome)));
        _width = padding.Left + columns.Count * column + (columns.Count - 1) * Gutter(pixel) + padding.Right;
        if (head is not null) _body.Children.Add(head);
        if (columns.Count == 1)
        {
            Stack(_body, sections, column, pixel);
        }
        else
        {
            var grid = new Grid();
            var tallest = 0.0;
            for (var c = 0; c < columns.Count; c++)
            {
                if (c > 0) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Gutter(pixel)) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column) });
                var stack = new StackPanel();
                Stack(stack, columns[c], column, pixel);
                Grid.SetColumn(stack, 2 * c);
                grid.Children.Add(stack);
                tallest = Math.Max(tallest, Tall(columns[c], pixel));
            }
            for (var c = 1; c < columns.Count; c++)
            {
                var rule = Rule(pixel, tallest);
                Grid.SetColumn(rule, 2 * c - 1);
                grid.Children.Add(rule);
            }
            _body.Children.Add(grid);
        }
        if (foot is not null)
        {
            _body.Children.Add(Divider(pixel, _width - padding.Left - padding.Right));
            _body.Children.Add(foot);
        }
        StartMarkers();
    }

    /// The sections in columns, as few as fit the room's height and width,
    /// each run as short as the cut allows; one column if none fits beside
    /// the drawer.
    private static List<List<UIElement>> Columns(List<UIElement> sections, double column, bool pixel, Size room)
    {
        var one = new List<List<UIElement>> { sections };
        if (sections.Count < 2) return one;
        foreach (var section in sections) section.Measure(new Size(column, double.PositiveInfinity));
        var padding = pixel ? PixelPadding : PaperPadding;
        var height = room.Height - padding.Top - padding.Bottom;
        if (Tall(sections, pixel) <= height) return one;
        List<List<UIElement>>? best = null;
        var shortest = double.MaxValue;
        for (var count = 2; count <= sections.Count; count++)
        {
            if (padding.Left + count * column + (count - 1) * Gutter(pixel) + padding.Right > room.Width) break;
            var (cuts, tallest) = Cut(sections, 0, count, pixel);
            if (tallest >= shortest) continue;
            shortest = tallest;
            best = new List<List<UIElement>>();
            var from = 0;
            foreach (var to in cuts.Append(sections.Count))
            {
                best.Add(sections.GetRange(from, to - from));
                from = to;
            }
            if (tallest <= height) break;
        }
        return best ?? one;
    }

    /// Where to cut the sections from `from` on into `count` runs so the
    /// tallest is as short as it can be: the index each later run starts
    /// at. Of equal cuts the earlier runs take more.
    private static (List<int> Cuts, double Tallest) Cut(List<UIElement> sections, int from, int count, bool pixel)
    {
        if (count == 1) return (new List<int>(), Tall(sections.GetRange(from, sections.Count - from), pixel));
        (List<int> Cuts, double Tallest) best = (new List<int>(), double.MaxValue);
        for (var cut = from + 1; cut <= sections.Count - count + 1; cut++)
        {
            var rest = Cut(sections, cut, count - 1, pixel);
            var tallest = Math.Max(Tall(sections.GetRange(from, cut - from), pixel), rest.Tallest);
            if (tallest <= best.Tallest) best = (rest.Cuts.Prepend(cut).ToList(), tallest);
        }
        return best;
    }

    /// A column's height: its measured sections and the dividers between.
    private static double Tall(List<UIElement> sections, bool pixel) =>
        sections.Sum(section => section.DesiredSize.Height) + (sections.Count - 1) * (pixel ? 2 * 9 + PixelPlate.Cell : 2 * 10 + 1);

    /// Between columns: the padding on each side of a divider.
    private static double Gutter(bool pixel) => (pixel ? PixelPadding.Left : PaperPadding.Left) * 2 + (pixel ? PixelPlate.Cell : 1);

    /// Sections one under another, a divider between each two.
    private static void Stack(Panel panel, List<UIElement> sections, double width, bool pixel)
    {
        for (var i = 0; i < sections.Count; i++)
        {
            if (i > 0) panel.Children.Add(Divider(pixel, width));
            panel.Children.Add(sections[i]);
        }
    }

    /// The divider between sections: Pixel's dashed a cell thick, Classic's a hairline.
    private static FrameworkElement Divider(bool pixel, double width) => pixel
        ? new Line
        {
            X2 = width,
            StrokeThickness = PixelPlate.Cell,
            StrokeDashArray = new DoubleCollection { 1, 1 },
            Stroke = Res<Brush>("DividerStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 9, 0, 9),
        }
        : new Rectangle
        {
            Height = 1,
            Fill = Res<Brush>("DividerStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 10, 0, 10),
        };

    /// The divider between columns, down the tallest: Pixel's dashed a cell
    /// wide on whole cells, Classic's a hairline.
    private static FrameworkElement Rule(bool pixel, double height) => pixel
        ? new Line
        {
            X1 = PixelPlate.Cell / 2,
            X2 = PixelPlate.Cell / 2,
            Y2 = Math.Floor(height / PixelPlate.Cell) * PixelPlate.Cell,
            Width = PixelPlate.Cell,
            StrokeThickness = PixelPlate.Cell,
            StrokeDashArray = new DoubleCollection { 1, 1 },
            Stroke = Res<Brush>("DividerStrokeColorDefaultBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        }
        : new Rectangle
        {
            Width = 1,
            Fill = Res<Brush>("DividerStrokeColorDefaultBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };

    // D6：Pixel 英文界面里任务名这一列用系统字体，像素字体画不了的中文标题照原样显示。
    private const string SystemFace = "system-face";
    private static readonly FontFamily SystemFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");

    /// Every line of a pixel panel in the pixel face, at a size that keeps
    /// its pixels whole. Weights stay regular: the face has no bold, and a
    /// synthetic one smears it; emphasis is the primary ink alone.
    internal static void UsePixelFace(Panel panel, double size)
    {
        foreach (var child in panel.Children) ApplyPixelFace(child, size);
    }

    private static void ApplyPixelFace(UIElement element, double size)
    {
        switch (element)
        {
            case Panel panel:
                UsePixelFace(panel, size);
                break;
            case Border { Child: { } child }:
                ApplyPixelFace(child, size);
                break;
            case ContentControl { Content: UIElement content }:
                ApplyPixelFace(content, size);
                break;
            case TextBlock { Tag: SystemFace } name when !L10n.IsChinese:
                // 系统字体有粗体：主对话名照 Classic 保留 SemiBold。
                name.FontFamily = SystemFont;
                name.FontSize = 12;
                break;
            case TextBlock text:
                text.FontFamily = PixelPlate.Font;
                text.FontSize = size;
                text.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
                text.CharacterSpacing = 0;
                foreach (var inline in text.Inlines) inline.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
                break;
        }
    }

    /// 量宽度之前先套上这张卡的字体：Pixel 的像素字体比系统字体宽。
    private T Faced<T>(T element) where T : UIElement
    {
        if (_face is { } size) ApplyPixelFace(element, size);
        return element;
    }

    private static double Wide(UIElement element)
    {
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return element.DesiredSize.Width;
    }

    /// The plan as a small chip in the agent's tint, shown on quota source headers
    /// (sunk from the card's title Head so the title stays clean).
    private static Border PlanChip(string plan, uint swatch, bool pixel, bool compact = false)
    {
        var ink = Brand.Rgb(swatch);
        var height = pixel ? double.NaN : compact ? 16 : 18;
        var radius = pixel ? 0 : compact ? 8 : 9;
        var pad = pixel
            ? new Thickness(compact ? PixelPlate.Cell : PixelPlate.Cell * 2, 0, compact ? PixelPlate.Cell : PixelPlate.Cell * 2, 0)
            : new Thickness(compact ? 5 : 7, 0, compact ? 5 : 7, 0);
        return new Border
        {
            Background = new SolidColorBrush(pixel ? Windows.UI.Color.FromArgb((byte)(_dark ? 0x40 : 0x2E), ink.R, ink.G, ink.B) : ClassicTokens.Tint(ink, _dark)),
            CornerRadius = new CornerRadius(radius),
            Height = height,
            Padding = pad,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = plan,
                FontSize = compact ? 9 : 10,
                LineHeight = pixel ? 0 : (compact ? 12 : 14),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                CharacterSpacing = 40,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Res<Brush>("TextFillColorPrimaryBrush"),
            },
        };
    }

    /// 一个模型的分段：头部一行（头像、纯模型名，右边是精简状态或“空闲”），单角色卡紧接眉栏电池槽（支持多源自适应堆叠），
    /// 再接任务列表、警告，单角色卡再加 token 行。
    private UIElement Section(StatusCard card, uint swatch, bool pixel, bool single, double column, Dictionary<string, StatusTaskState> states)
    {
        // Rows indent past the face; the pixel panel keeps whole cells.
        var indent = pixel ? 14.0 : 24.0;
        var panel = new StackPanel();
        panel.Children.Add(Head(card, swatch, pixel, column));
        if (single && card.Quota is { Sources.Count: > 0 } own)
        {
            panel.Children.Add(QuotaBrow(own, swatch, pixel));
        }
        if (card.TaskRows.Count > 0)
        {
            panel.Children.Add(Tasks(card.TaskRows, indent, column - indent, pixel, states));
        }
        else if (card.Loading)
        {
            panel.Children.Add(Caption(L10n.Tr("Reading sessions…"), "TextFillColorTertiaryBrush", new Thickness(indent, 8, 0, 0)));
        }
        if (card.Warnings.Count > 0) panel.Children.Add(Warnings(card.Warnings, indent, pixel));
        if (single && card.Tokens is { } tokens)
        {
            panel.Children.Add(TokenLine(tokens, indent, column - indent, pixel, $"tokens:{(int)card.Provider}", card.TaskRows.Count > 0 ? 12 : 8));
        }
        return panel;
    }

    /// 头部一行。左侧为头像与纯模型名（Plan Chip 已下沉至对应额度来源池头）；
    /// 右侧显示精简状态（无任务时为“空闲”/应用不在，有任务时为最紧急汇总）。
    private FrameworkElement Head(StatusCard card, uint swatch, bool pixel, double column)
    {
        var who = new StackPanel { Orientation = Orientation.Horizontal };
        who.Children.Add(pixel
            ? new Rectangle
            {
                Width = 3 * PixelPlate.Cell,
                Height = 3 * PixelPlate.Cell,
                Fill = Brand.Brush(swatch),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 8, 0),
            }
            : new FaceChip(16, Brand.Rgb(swatch))
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            });
        who.Children.Add(new TextBlock
        {
            Text = card.Name,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        FrameworkElement? right = null;
        if (card.TaskRows.Count > 0)
        {
            var tally = StatusTaskRows.Tally(card.TaskRows);
            var status = Caption(StatusTaskRows.Summary(card.TaskRows, urgentOnly: true), "TextFillColorSecondaryBrush");
            if (tally.Errors > 0) status.Foreground = Ink("Critical");
            else if (tally.Waiting > 0) status.Foreground = Ink("Caution");
            right = status;
        }
        else if (!card.Loading)
        {
            right = Caption(card.Away ?? L10n.Tr("Idle"), "TextFillColorTertiaryBrush");
        }
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Place(head, who, 0, 0);
        if (right is null) return head;
        Faced(who);
        Faced(right);
        bool Fits() => Wide(who) + 8 + Wide(right) <= column;
        if (!Fits())
        {
            // 有任务汇总空间不足时省略；离线原因 / Idle 只要剩宽 >= 24 DIP 就保留并在 1* 列内截断显示。
            if (card.TaskRows.Count > 0 || column - Wide(who) - 8 < 24) return head;
        }
        right.VerticalAlignment = VerticalAlignment.Center;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        Place(head, right, 0, 1);
        return head;
    }

    /// 供 Classic M4 Refresh 动画把整块眉栏电池槽（含多源自适应堆叠）当作唯一原子元素比对与平滑淡入/淡出
    /// （Grid 原生支持 CornerRadius/Padding/Background 且非密封）。
    private sealed class QuotaBrowPlate : Grid
    {
        public string Signature { get; set; } = "";
    }

    /// 眉栏电池槽（方案 C 自适应堆叠）：
    /// - 单一原生直属源省略来源小标题行（+0 DIP），保持紧凑满宽双电池；
    /// - 跨宿主共享池或多源堆叠时，每个来源块上方渲染紧凑来源小标题行（左 1* SourceLabel + 右 Auto 下沉 PlanChip），
    ///   多来源块间保留 8 DIP（Pixel 偶数 2-DIP）间距与细微分隔线，电池条 100% 沿用满尺寸（Pixel 68×14 / Classic 65.5×14）；
    /// - 所有来源块均包裹在同一个外层 QuotaBrowPlate 内以守住 Classic M4 原子交换不变量。
    private static QuotaBrowPlate QuotaBrow(StatusQuota quota, uint swatch, bool pixel, Thickness? margin = null, bool allowHeaders = true)
    {
        var stripColor = pixel
            ? Brand.Rgb(_dark ? 0x262731u : 0xF4EFE3u)
            : Brand.Rgb(_dark ? 0x32333Bu : 0xF4F5F8u);
        var plate = new QuotaBrowPlate
        {
            Margin = margin ?? new Thickness(0, 8, 0, 0),
            Padding = pixel ? new Thickness(6, 6, 6, 6) : new Thickness(9, 6, 9, 6),
            CornerRadius = new CornerRadius(pixel ? 0 : 6),
            Background = new SolidColorBrush(stripColor),
        };

        var sources = quota.Sources;
        var showHeaders = allowHeaders && quota.ShowsSourceHeaders;
        var ink = Brand.Rgb(swatch);
        var sig = new StringBuilder();
        sig.Append(swatch.ToString(CultureInfo.InvariantCulture))
            .Append('|').Append(showHeaders ? 'H' : 'h')
            .Append('|').Append(sources.Count.ToString(CultureInfo.InvariantCulture));

        var stack = new StackPanel();
        for (var s = 0; s < sources.Count; s++)
        {
            var source = sources[s];
            sig.Append('#').Append(source.PoolId)
                .Append('|').Append(source.SourceLabel)
                .Append('|').Append(source.IsNativeDirect ? '1' : '0')
                .Append('|').Append(source.Plan ?? "")
                .Append('|').Append(source.Stale ? '1' : '0');

            if (s > 0)
            {
                // 多来源块间 8 DIP（上下各 4 DIP，Pixel 保持偶数 2-DIP 格）间距 + 细微分隔线。
                stack.Children.Add(new Rectangle
                {
                    Height = pixel ? PixelPlate.Cell : 1,
                    Fill = Res<Brush>("DividerStrokeColorDefaultBrush"),
                    Opacity = pixel ? 0.55 : 0.65,
                    Margin = new Thickness(0, 4, 0, 4),
                });
            }

            if (showHeaders)
            {
                var header = new Grid
                {
                    ColumnSpacing = 6,
                    Margin = new Thickness(0, 0, 0, 4),
                };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var sourceText = new TextBlock
                {
                    Text = source.SourceLabel,
                    FontSize = 10,
                    FontWeight = pixel ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Res<Brush>(source.Stale ? "TextFillColorTertiaryBrush" : "TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                    MaxLines = 1,
                };
                Place(header, sourceText, 0, 0);

                if (source.Plan is { Length: > 0 } plan)
                {
                    var chip = PlanChip(plan, swatch, pixel, compact: true);
                    chip.HorizontalAlignment = HorizontalAlignment.Right;
                    if (source.Stale) chip.Opacity = 0.65;
                    Place(header, chip, 0, 1);
                }

                stack.Children.Add(header);
            }

            var row = new Grid { ColumnSpacing = pixel ? 8 : 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var count = Math.Min(2, source.Windows.Count);
            for (var i = 0; i < count; i++)
            {
                var window = source.Windows[i];
                var ratio = window.DisplayRatio;
                sig.Append('|').Append(window.Label)
                    .Append(':').Append(window.Value)
                    .Append(':').Append(ratio is { } r && double.IsFinite(r)
                        ? Math.Round(Math.Clamp(r, 0, 1), 3).ToString("0.000", CultureInfo.InvariantCulture)
                        : "null")
                    .Append(':').Append(window.Warn ? '1' : '0')
                    .Append(':').Append(window.Used is null ? '1' : '0');

                var cell = new Grid { ColumnSpacing = pixel ? 4 : 5 };
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var label = new TextBlock
                {
                    Text = window.Label,
                    FontSize = 11,
                    Foreground = Res<Brush>("TextFillColorTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                FrameworkElement battery;
                if (pixel)
                {
                    var px = new PixelBattery(10);
                    px.Set(ratio, ink, window.Warn, _dark, source.Stale);
                    battery = px;
                }
                else
                {
                    var cl = new ClassicBattery();
                    cl.Set(ratio, ink, window.Warn, _dark, source.Stale);
                    battery = cl;
                }
                var value = new TextBlock
                {
                    Text = window.Value,
                    FontSize = 11,
                    Foreground = window.Warn ? Ink("Critical")
                        : Res<Brush>(source.Stale || window.Used is null ? "TextFillColorTertiaryBrush" : "TextFillColorSecondaryBrush"),
                    FontWeight = window.Warn && !pixel ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                Place(cell, label, 0, 0);
                Place(cell, battery, 0, 1);
                Place(cell, value, 0, 2);
                Place(row, cell, 0, i);
            }

            stack.Children.Add(row);
        }

        plate.Children.Add(stack);
        plate.Signature = sig.ToString();
        return plate;
    }

    private static readonly FontFamily Icons = new("Segoe Fluent Icons,Segoe MDL2 Assets");

    /// 全员卡的面板头：第一行左为跨角色汇总、右为钉住角色简称；第二行（有额度时）复用同款眉栏电池槽。
    private FrameworkElement PanelHead(Request request, HoverCardPanel panel, double width)
    {
        var rows = request.Sections.SelectMany(section => section.Card.TaskRows).ToList();
        var tally = StatusTaskRows.Tally(rows);
        TextBlock Summary(bool urgentOnly)
        {
            var text = Caption(StatusTaskRows.Summary(rows, urgentOnly), "TextFillColorSecondaryBrush");
            if (tally.Errors > 0) text.Foreground = Ink("Critical");
            else if (tally.Waiting > 0) text.Foreground = Ink("Caution");
            return Faced(text);
        }
        var row = new Grid
        {
            ColumnSpacing = 8,
            Width = width,
            MaxWidth = width,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = Summary(false);
        if (panel.Pinned is { Sources.Count: > 0 })
        {
            var right = Faced(Caption(panel.PinnedName, "TextFillColorTertiaryBrush"));
            if (Wide(left) + 8 + Wide(right) > width) left = Summary(true);
            right.HorizontalAlignment = HorizontalAlignment.Right;
            right.VerticalAlignment = VerticalAlignment.Center;
            Place(row, right, 0, 1);
        }
        left.VerticalAlignment = VerticalAlignment.Center;
        Place(row, left, 0, 0);

        var container = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        container.Children.Add(row);
        if (panel.Pinned is { Sources.Count: > 0 } pinned)
        {
            var pinnedSwatch = panel.PinnedSwatch != 0
                ? panel.PinnedSwatch
                : Brand.Readable(DrawerLooks.Swatch(DisplayProvider.Claude, request.Pixel ? CharacterTheme.Pixel : CharacterTheme.Classic), _dark);
            // 面板头第一行右侧已标出对应模型/池标签，电池槽不再重复画来源小标题行。
            var brow = QuotaBrow(pinned, pinnedSwatch, request.Pixel, new Thickness(0, 6, 0, 0), allowHeaders: false);
            brow.Width = width;
            brow.MaxWidth = width;
            brow.HorizontalAlignment = HorizontalAlignment.Left;
            container.Children.Add(brow);
        }
        return container;
    }

    /// 留在卡上的 agent 警告：图标加二级墨色的文字，可以折行。不用红色，这不是任务出错。
    private static FrameworkElement Warnings(IReadOnlyList<string> warnings, double indent, bool pixel)
    {
        var line = new Grid { Margin = new Thickness(indent, 8, 0, 0), ColumnSpacing = 6 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FrameworkElement sign;
        if (pixel)
        {
            var icon = PixelIcons.Icon("warning");
            icon.Foreground = Res<Brush>("TextFillColorSecondaryBrush");
            sign = icon;
        }
        else
        {
            sign = new FontIcon { Glyph = "", FontSize = 12, FontFamily = Icons, Foreground = Res<Brush>("TextFillColorSecondaryBrush") };
        }
        sign.VerticalAlignment = VerticalAlignment.Top;
        sign.Margin = new Thickness(0, 2, 0, 0);
        Place(line, sign, 0, 0);
        var text = Caption(string.Join(" · ", warnings), "TextFillColorSecondaryBrush");
        text.TextTrimming = TextTrimming.None;
        text.TextWrapping = TextWrapping.Wrap;
        Place(line, text, 0, 1);
        return line;
    }

    /// Token 行：先试一行“今天 1.2M · 本月 38.4M”，放不下就回退成两行（今天、本月各一行，
    /// 数字右对齐）。回退过的在卡关闭前保持两行。
    private FrameworkElement TokenLine(StatusTokens tokens, double indent, double width, bool pixel, string id, double top)
    {
        var labelWidth = pixel ? PixelLabelWidth : LabelWidth;
        var line = new Grid { Margin = new Thickness(indent, top, 0, 0), ColumnSpacing = 8, RowSpacing = 2 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Caption(tokens.Label, "TextFillColorSecondaryBrush");
        label.VerticalAlignment = VerticalAlignment.Top;
        Place(line, label, 0, 0);
        if (tokens.TodayNumber.Length == 0)
        {
            Place(line, Caption(tokens.Today, "TextFillColorTertiaryBrush"), 0, 1);
            return line;
        }
        if (!_shortened.Contains(id))
        {
            var one = Faced(Emphasised($"{tokens.Today} · {tokens.Month}", tokens.TodayNumber, tokens.MonthNumber));
            if (Wide(one) <= width - labelWidth - 8)
            {
                Place(line, one, 0, 1);
                return line;
            }
            _shortened.Add(id);
        }
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pixel ? PixelValueWidth : ValueWidth) });
        line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRowSpan(label, 2);
        Place(line, Caption(L10n.Tr("Today"), "TextFillColorSecondaryBrush"), 0, 1);
        Place(line, Caption(L10n.Tr("This month"), "TextFillColorSecondaryBrush"), 1, 1);
        var today = Emphasised(tokens.TodayNumber, tokens.TodayNumber);
        today.HorizontalAlignment = HorizontalAlignment.Right;
        Place(line, today, 0, 2);
        var month = Emphasised(tokens.MonthNumber, tokens.MonthNumber);
        month.HorizontalAlignment = HorizontalAlignment.Right;
        Place(line, month, 1, 2);
        return line;
    }

    private static void Place(Grid grid, FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static TextBlock Caption(string text, string brush, Thickness margin = default) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Res<Brush>(brush),
        Margin = margin,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// A tertiary phrase whose numbers are lifted to primary ink.
    private static TextBlock Emphasised(string phrase, params string[] numbers)
    {
        var text = new TextBlock { FontSize = 12, Foreground = Res<Brush>("TextFillColorTertiaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
        Append(text, phrase, numbers);
        return text;
    }

    /// Adds phrase to text, lifting each number, found in order, to primary ink.
    private static void Append(TextBlock text, string phrase, IReadOnlyList<string> numbers)
    {
        var from = 0;
        foreach (var number in numbers)
        {
            var at = phrase.IndexOf(number, from, StringComparison.Ordinal);
            if (at < 0 || number.Length == 0) continue;
            if (at > from) text.Inlines.Add(new Run { Text = phrase[from..at] });
            text.Inlines.Add(new Run
            {
                Text = number,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Res<Brush>("TextFillColorPrimaryBrush"),
            });
            from = at + number.Length;
        }
        if (from < phrase.Length) text.Inlines.Add(new Run { Text = phrase[from..] });
    }

    /// Fluent's inks, or Classic's on the paper card.
    private static T Res<T>(string key) => _paperInk && Paper(key) is T paper ? paper : Fluent.Resource<T>(key, _dark);

    private static object? Paper(string key) => key switch
    {
        "TextFillColorPrimaryBrush" => ClassicTokens.Brush("Text", _dark),
        "TextFillColorSecondaryBrush" => ClassicTokens.Brush("Text2", _dark),
        "TextFillColorTertiaryBrush" => ClassicTokens.Brush("Text3", _dark),
        "SystemFillColorCriticalBrush" => ClassicTokens.Brush("Critical", _dark),
        "DividerStrokeColorDefaultBrush" => ClassicTokens.Brush("LineSoft", _dark),
        _ => null,
    };

    /// 状态色（Caution、Critical、Success）取这套外观自己的 token。
    private static SolidColorBrush Ink(string token) => _paperInk ? ClassicTokens.Brush(token, _dark) : PixelTokens.Brush(token, _dark);
}
