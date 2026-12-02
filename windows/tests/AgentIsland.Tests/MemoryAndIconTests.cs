using AgentIsland.WinUI.Platform;
using AgentIsland.WinUI.Shell;

namespace AgentIsland.Tests;

/// 验证内存诊断按环境变量按需开启，以及 PixelIcons 的光栅化尺寸与有界缓存逻辑。
public static class MemoryAndIconTests
{
    public static void RunAll()
    {
        RunMemoryDiagnosticsSwitch();
        RunRasterizePixels();
        RunBoundedIconCache();
        Console.WriteLine("MemoryAndIconTests GREEN");
    }

    private static void RunMemoryDiagnosticsSwitch()
    {
        var cases = new (string? Value, bool Expected)[]
        {
            (null, false),
            ("", false),
            ("0", false),
            ("false", false),
            ("true", false),
            (" 1 ", false),
            ("2", false),
            ("1", true),
        };
        foreach (var (value, expected) in cases)
        {
            var actual = MemoryDiagnostics.IsEnabled(value);
            if (actual != expected)
            {
                throw new Exception($"MemoryDiagnostics.IsEnabled({value ?? "<null>"}) = {actual}, expected {expected}");
            }
        }

        var prior = Environment.GetEnvironmentVariable(MemoryDiagnostics.EnableVariable);
        try
        {
            Environment.SetEnvironmentVariable(MemoryDiagnostics.EnableVariable, null);
            if (MemoryDiagnostics.IsEnabled()) throw new Exception("MemoryDiagnostics should be disabled when LIMEN_MEMDIAG is unset");

            Environment.SetEnvironmentVariable(MemoryDiagnostics.EnableVariable, "0");
            if (MemoryDiagnostics.IsEnabled()) throw new Exception("MemoryDiagnostics should be disabled when LIMEN_MEMDIAG=0");

            Environment.SetEnvironmentVariable(MemoryDiagnostics.EnableVariable, "1");
            if (!MemoryDiagnostics.IsEnabled()) throw new Exception("MemoryDiagnostics should be enabled when LIMEN_MEMDIAG=1");
        }
        finally
        {
            Environment.SetEnvironmentVariable(MemoryDiagnostics.EnableVariable, prior);
        }
        Console.WriteLine("PASS MemoryDiagnosticsSwitch");
    }

    private static void RunRasterizePixels()
    {
        var cases = new (double Size, double Scale, uint PrimaryDpi, int Expected)[]
        {
            (20, 0, 96, 20),
            (20, 0, 120, 25),
            (20, 0, 144, 30),
            (20, 0, 192, 40),
            (20, 2.0, 96, 40),
            (20, 1.25, 144, 25),
            (20, 0, 0, 20),
            (20, 0.5, 96, 20),
            (20, double.NaN, 96, 20),
        };
        foreach (var (size, scale, dpi, expected) in cases)
        {
            var actual = PixelIconSizing.RasterizePixels(size, scale, dpi);
            if (actual != expected)
            {
                throw new Exception($"RasterizePixels({size}, {scale}, {dpi}) = {actual}, expected {expected}");
            }
        }
        Console.WriteLine("PASS RasterizePixels");
    }

    private static void RunBoundedIconCache()
    {
        var cache = new BoundedIconCache<(string[] Rows, int Px), object>(capacity: 3);
        var rowsA = new[] { "a" };
        var rowsB = new[] { "b" };
        var rowsC = new[] { "c" };
        var rowsD = new[] { "d" };
        var objA = new object();
        var objB = new object();
        var objC = new object();
        var objD = new object();

        cache.Set((rowsA, 30), objA);
        cache.Set((rowsB, 30), objB);
        cache.Set((rowsC, 30), objC);
        if (!cache.TryGet((rowsA, 30), out var hitA) || !ReferenceEquals(hitA, objA))
        {
            throw new Exception("Expected cache hit for rowsA");
        }

        // 超出容量上限后淘汰最旧条目 rowsA，总数保持在上限内。
        cache.Set((rowsD, 30), objD);
        if (cache.Count != 3 || cache.TryGet((rowsA, 30), out _) || !cache.TryGet((rowsD, 30), out _))
        {
            throw new Exception($"Unexpected eviction state: count={cache.Count}");
        }

        // RemoveIfSame 只移除同一实例，不误删后来替换的新实例。
        var objB2 = new object();
        cache.Set((rowsB, 30), objB2);
        if (cache.RemoveIfSame((rowsB, 30), objB))
        {
            throw new Exception("RemoveIfSame should not remove replaced entry");
        }
        if (!cache.RemoveIfSame((rowsB, 30), objB2) || cache.TryGet((rowsB, 30), out _))
        {
            throw new Exception("RemoveIfSame should remove matching entry");
        }

        // 回归：失败移除后重新写入同键，不应在顺序链表里残留幽灵键导致满容淘汰误删新条目。
        var small = new BoundedIconCache<string, object>(capacity: 2);
        var a1 = new object();
        var a2 = new object();
        var b1 = new object();
        var c1 = new object();
        small.Set("A", a1);
        if (!small.RemoveIfSame("A", a1)) throw new Exception("Expected RemoveIfSame(A, a1) to succeed");
        small.Set("B", b1);
        small.Set("A", a2);
        small.Set("C", c1);
        if (small.Count != 2
            || small.TryGet("B", out _)
            || !small.TryGet("A", out var hitA2) || !ReferenceEquals(hitA2, a2)
            || !small.TryGet("C", out var hitC1) || !ReferenceEquals(hitC1, c1))
        {
            throw new Exception("Ghost key regression: expected A=a2 and C=c1 to remain and oldest B=b1 to be evicted");
        }
        Console.WriteLine("PASS BoundedIconCache");
    }
}
