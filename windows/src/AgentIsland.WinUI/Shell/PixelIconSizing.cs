namespace AgentIsland.WinUI.Shell;

/// PixelIcons 的纯计算辅助：按目标缩放计算光栅化像素边长，并提供有界缓存。
/// 不依赖 WinUI 类型，便于在 AgentIsland.Tests 中直接单测。
internal static class PixelIconSizing
{
    internal const int MaxSvgCacheEntries = 64;

    /// 返回 SVG 光栅化的整数像素边长（至少为逻辑 DIP 尺寸）。
    /// scale > 0 时直接使用调用方给定的窗口缩放，否则回退到主屏 DPI。
    public static int RasterizePixels(double dipSize, double scale, uint primaryDpi)
    {
        var effectiveScale = scale > 0 ? scale : primaryDpi / 96.0;
        var floor = (int)dipSize;
        if (double.IsNaN(effectiveScale) || double.IsInfinity(effectiveScale) || effectiveScale <= 0) return floor;
        return Math.Max(floor, (int)Math.Ceiling(dipSize * effectiveScale));
    }
}

/// 固定容量的 FIFO 缓存，供 UI 线程上的 SvgImageSource 复用，防止多 DPI 场景下无限增长。
internal sealed class BoundedIconCache<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, (TValue Value, LinkedListNode<TKey> Node)> _entries = new();
    private readonly LinkedList<TKey> _order = new();

    public BoundedIconCache(int capacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    public int Count => _entries.Count;

    public bool TryGet(TKey key, out TValue value)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            value = entry.Value;
            return true;
        }
        value = null!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        if (_entries.TryGetValue(key, out var existing))
        {
            _order.Remove(existing.Node);
        }
        else
        {
            while (_entries.Count >= _capacity && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _entries.Remove(oldest.Value);
            }
        }
        var node = _order.AddLast(key);
        _entries[key] = (value, node);
    }

    /// 仅当缓存中仍是同一实例时移除，避免异步加载失败时误删后续新建的条目。
    public bool RemoveIfSame(TKey key, TValue expected)
    {
        if (_entries.TryGetValue(key, out var entry) && ReferenceEquals(entry.Value, expected))
        {
            _order.Remove(entry.Node);
            _entries.Remove(key);
            return true;
        }
        return false;
    }
}
