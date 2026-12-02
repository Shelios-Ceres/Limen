using System.Text;
using AgentIsland.Model;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace AgentIsland.WinUI.Shell;

/// The pixel kit's icons: one-colour drawings that take their element's
/// foreground, each standing in for a Segoe Fluent glyph, and the agents'
/// faces and the app logo in their own colours.
internal static partial class PixelIcons
{
    private const double C = PixelPlate.Cell;
    private const double Size = 10 * C;
    private static readonly BoundedIconCache<(string[] Rows, (char Key, uint Rgb)[] Colors, int Px), SvgImageSource> SvgCache = new(PixelIconSizing.MaxSvgCacheEntries);

    /// The icon drawn for a Segoe Fluent glyph, or null where the kit has none.
    public static string? NameFor(string glyph)
    {
        if (glyph.Length != 1) return null;
        var code = ((int)glyph[0]).ToString("X4");
        foreach (var (name, (replaces, _)) in Grids)
        {
            if (replaces == code) return name;
        }
        return null;
    }

    public static PathIcon Icon(string name) => new() { Data = Geometry(name), Width = Size, Height = Size };

    /// Whole-cell rectangles, a row's run of filled cells at a time. A
    /// fill-less line pins the bounds to the full 20 DIP, so an icon whose
    /// edge rows are empty still measures, and lines up, like the rest.
    /// 使用单 PathGeometry 代替 GeometryGroup，避免 WinUI 组合几何的额外原生分配。
    public static Geometry Geometry(string name)
    {
        var geometry = new PathGeometry();
        geometry.Figures.Add(new PathFigure
        {
            StartPoint = new Point(0, 0),
            IsClosed = false,
            IsFilled = false,
            Segments = { new LineSegment { Point = new Point(Size, Size) } },
        });
        foreach (var (x, y, length) in Runs(Grids[name].Rows, '#'))
        {
            geometry.Figures.Add(PixelPlate.RectFigure(x * C, y * C, length * C, C));
        }
        return geometry;
    }

    /// The same drawing as path markup, for templates.
    public static string Markup(string name) => string.Concat(Runs(Grids[name].Rows, '#')
        .Select(run => $"M{run.X * C},{run.Y * C}h{run.Length * C}v{C}h-{run.Length * C}z"));

    /// The face of the look the agent wears in the pixel set.
    public static ImageSource Face(DisplayProvider provider, double scale = 0) =>
        Face(provider, LookCatalog.Of(CharacterTheme.Pixel, provider).Id, scale);

    /// A look's face; an id with no face of its own (the default) gets the agent's.
    public static ImageSource Face(DisplayProvider provider, string lookId, double scale = 0)
    {
        var character = provider.Character();
        return Svg(LookFaceGrids.TryGetValue((character, lookId), out var art) ? art : FaceGrids[character], scale);
    }

    public static ImageSource Logo(double scale = 0) => Svg(LogoGrid, scale);

    private static IEnumerable<(int X, int Y, int Length)> Runs(string[] rows, char key)
    {
        for (var y = 0; y < rows.Length; y++)
        {
            for (var x = 0; x < rows[y].Length;)
            {
                if (rows[y][x] != key)
                {
                    x++;
                    continue;
                }
                var start = x;
                while (x < rows[y].Length && rows[y][x] == key) x++;
                yield return (start, y, x - start);
            }
        }
    }

    /// Vector rather than a bitmap, so the cells stay sharp at any scale.
    /// 必须显式设置 RasterizePixelWidth/Height 并复用实例：未设光栅化尺寸时 WinUI 会为每个
    /// SvgImageSource 分配 ~14 MiB 原生表面，且重复开窗会持续堆积。
    private static ImageSource Svg((string[] Rows, (char Key, uint Rgb)[] Colors) art, double scale = 0)
    {
        var px = PixelIconSizing.RasterizePixels(Size, scale, Platform.Win32.PrimaryDpi());
        var key = (art.Rows, art.Colors, px);
        if (SvgCache.TryGet(key, out var cached)) return cached;

        var svg = new StringBuilder($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Size}\" height=\"{Size}\" viewBox=\"0 0 {Size} {Size}\" shape-rendering=\"crispEdges\">");
        foreach (var (colorKey, rgb) in art.Colors)
        {
            svg.Append($"<path fill=\"#{rgb:X6}\" d=\"");
            foreach (var (x, y, length) in Runs(art.Rows, colorKey)) svg.Append($"M{x * C} {y * C}h{length * C}v{C}h-{length * C}z");
            svg.Append("\"/>");
        }
        svg.Append("</svg>");
        var source = new SvgImageSource
        {
            RasterizePixelWidth = px,
            RasterizePixelHeight = px,
        };
        SvgCache.Set(key, source);
        _ = LoadAsync(key, source, svg.ToString());
        return source;
    }

    private static async Task LoadAsync((string[] Rows, (char Key, uint Rgb)[] Colors, int Px) key, SvgImageSource source, string svg)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteString(svg);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var status = await source.SetSourceAsync(stream);
            if (status != SvgImageSourceLoadStatus.Success)
            {
                SvgCache.RemoveIfSame(key, source);
                CrashLog.Write(new InvalidOperationException($"SVG load status: {status}"), "PixelIcons.Svg");
            }
        }
        catch (Exception error)
        {
            SvgCache.RemoveIfSame(key, source);
            CrashLog.Write(error, "PixelIcons.Svg");
        }
    }
}
