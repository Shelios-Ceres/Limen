namespace AgentIsland.WinUI.Drawer;

/// 悬浮卡的两步测高结果：最终卡片高度、内容视口高度，以及是否需要开启垂直滚动。
internal readonly record struct CardHeightResult(double CardHeight, double ViewportHeight, bool Scrollable);

/// 悬浮卡纯布局计算（不依赖 WinUI 视觉树，可直接在单元测试中验证）：
/// 卡片宽度、工作区 78% 动态限高、两步精确测高、屏幕边界 clamp。
internal static class HoverCardLayout
{
    public const double ClassicCardWidth = 324;
    // Pixel 英文像素字体比系统字体更宽。
    public const double PixelCardWidth = 336;
    /// 单角色卡与全员卡统一遵循工作区高度 78% 上限。
    public const double MaxHeightRatio = 0.78;
    /// 超矮窗口 / 极端缩放下的最小限高保护（DIP）。
    public const double MinMaxHeight = 120;
    /// 卡片与工作区四边的最小安全边距（DIP）。
    public const double AreaMargin = 6;

    /// 工作区扣除上下安全边距后的 78% 限高，向下取整并做最小下限保护。
    public static double MaxCardHeight(double areaHeight) =>
        Math.Max(MinMaxHeight, Math.Floor(Math.Max(0, areaHeight - AreaMargin * 2) * MaxHeightRatio));

    /// 两步精确测量结算：
    /// - 自然高度不超过限高时精准贴合内容、关闭垂直滚动；
    /// - 超过限高时锁定在限高并启用内部垂直滚动，视口高度扣除上下内边距。
    public static CardHeightResult ResolveHeight(double naturalBodyHeight, double paddingTop, double paddingBottom, double areaHeight)
    {
        var body = Math.Max(0, naturalBodyHeight);
        var verticalPadding = Math.Max(0, paddingTop) + Math.Max(0, paddingBottom);
        var totalNatural = body + verticalPadding;
        var maxCardHeight = MaxCardHeight(areaHeight);
        if (totalNatural <= maxCardHeight)
        {
            return new CardHeightResult(totalNatural, body, Scrollable: false);
        }
        var cardHeight = Math.Max(verticalPadding, maxCardHeight);
        return new CardHeightResult(cardHeight, Math.Max(0, cardHeight - verticalPadding), Scrollable: true);
    }

    /// 垂直弹出位置：围绕瞄准点居中并限制在工作区上下安全边距内，绝不溢出底边。
    public static double ClampTop(double aim, double cardHeight, double areaTop, double areaBottom)
    {
        var minTop = areaTop + AreaMargin;
        var maxTop = Math.Max(minTop, areaBottom - AreaMargin - cardHeight);
        return Math.Clamp(aim - cardHeight / 2, minTop, maxTop);
    }

    /// 水平弹出位置：限制在工作区左右安全边距内。
    public static double ClampLeft(double preferredLeft, double cardWidth, double areaLeft, double areaRight)
    {
        var minLeft = areaLeft + AreaMargin;
        var maxLeft = Math.Max(minLeft, areaRight - AreaMargin - cardWidth);
        return Math.Clamp(preferredLeft, minLeft, maxLeft);
    }
}

/// 记住哪些主对话行在特定指标形态（是否包含速度）下放不下、需要把指标折到第 3 行：
/// - 同态下保持稳定，避免状态词微调时在 2 行和 3 行之间来回抖动；
/// - 速度消失只剩缓存率（hasSpeed=false）或重新出现速度（hasSpeed=true）时按各自形态独立判定，
///   允许只剩缓存率、右侧变宽敞后回弹回第 2 行单行显示。
internal sealed class MetricsWrapMemory
{
    private readonly HashSet<(string RowId, bool HasSpeed)> _below = new();

    public bool ShouldPlaceBelow(string rowId, bool hasSpeed, Func<bool> fitsInline)
    {
        var key = (rowId, hasSpeed);
        if (_below.Contains(key)) return true;
        if (fitsInline()) return false;
        _below.Add(key);
        return true;
    }

    public void Clear() => _below.Clear();
}
