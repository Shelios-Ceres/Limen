namespace AgentIsland.Model;

/// 纯计算辅助：像素电池格数、Classic 电池填充宽度与 Critical 告警阈值。
public static class QuotaBatteryMath
{
    /// 按展示比例（0..1）换算像素电池的填充格数：
    /// null、NaN 或 <= 0 为 0 格；任意非零正比例至少保底 1 格，满格为 cells。
    public static int FilledCells(double? ratio, int cells = 10)
    {
        if (cells <= 0 || ratio is not { } r || double.IsNaN(r)) return 0;
        var clamped = Math.Clamp(r, 0, 1);
        if (clamped <= 0) return 0;
        return Math.Clamp((int)Math.Round(clamped * cells, MidpointRounding.AwayFromZero), 1, cells);
    }

    /// Classic 圆角电池内部填充宽度：null、NaN 或 <= 0 为 0；非零正比例至少保底 minNonZeroWidth。
    public static double ClassicFillWidth(double? ratio, double innerMaxWidth, double minNonZeroWidth = 4.0)
    {
        if (!double.IsFinite(innerMaxWidth) || innerMaxWidth <= 0 || ratio is not { } r || double.IsNaN(r) || r <= 0) return 0;
        var clamped = Math.Clamp(r, 0, 1);
        var safeMin = double.IsFinite(minNonZeroWidth) ? Math.Max(0, minNonZeroWidth) : 0;
        var minWidth = Math.Min(innerMaxWidth, safeMin);
        return Math.Min(innerMaxWidth, Math.Max(minWidth, Math.Round(clamped * innerMaxWidth)));
    }

    /// 告警阈值严格锚定实际已用比例（Used >= 0.9，即剩余 <= 10%）。
    public static bool IsCritical(double? used) => used is { } u && !double.IsNaN(u) && u >= 0.9;
}
