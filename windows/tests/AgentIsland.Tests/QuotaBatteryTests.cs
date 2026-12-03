using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using AgentIsland.WinUI.Drawer;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

public static class QuotaBatteryTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("QuotaDisplayModeStore defaults to Remaining and round-trips explicit preference", TestDefaultRemainingAndRoundTrip),
            ("StatusTaskRows emits compact percent and ratio while StatusCards keeps full wording", TestCompactQuotaAndFullMeterWording),
            ("StatusTaskRows.QuotaOf keeps only primary 5h/Wk buckets and filters AGY 3P pool", TestAgyTwoBucketFilter),
            ("StatusQuotaWindow preserves 3-arg constructor compatibility and DisplayRatio fallback", TestStatusQuotaWindowCompat),
            ("QuotaBatteryMath.FilledCells and ClassicFillWidth cover all boundary values", TestBatteryMathBoundaries),
            ("Critical warning anchors strictly to Used >= 0.9 in both Used and Remaining modes", TestCriticalThreshold),
            ("HoverCardContentKey rebuilds when quota ratio or panel pinned swatch changes", TestContentKeySensitivity),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("QuotaBatteryTests GREEN");
    }

    private static void TestDefaultRemainingAndRoundTrip()
    {
        // 未写入过偏好键时，默认口径必须是 Remaining (true)。
        Expect(Preferences.Get<bool?>("AgentIsland.quotaShowsRemaining") is null, "quota mode preference starts unset");
        Expect(QuotaDisplayModeStore.Shared.ShowsRemaining, "default quota mode is Remaining");
        Expect(Math.Abs(QuotaDisplayModeStore.DisplayValue(0.03, showsRemaining: true) - 97.0) < 0.001, "0.03 used -> 97 remaining");
        Expect(Math.Abs(QuotaDisplayModeStore.DisplayValue(0.03, showsRemaining: false) - 3.0) < 0.001, "0.03 used -> 3 used");

        try
        {
            QuotaDisplayModeStore.Shared.ShowsRemaining = false;
            Expect(!QuotaDisplayModeStore.Shared.ShowsRemaining, "switching to Used takes effect");
            Preferences.Forget();
            Expect(Preferences.Get<bool?>("AgentIsland.quotaShowsRemaining") == false, "Used mode persists and reloads from disk");

            QuotaDisplayModeStore.Shared.ShowsRemaining = true;
            Expect(QuotaDisplayModeStore.Shared.ShowsRemaining, "switching back to Remaining takes effect");
            Preferences.Forget();
            Expect(Preferences.Get<bool?>("AgentIsland.quotaShowsRemaining") == true, "Remaining mode persists and reloads from disk");
        }
        finally
        {
            QuotaDisplayModeStore.Shared.ShowsRemaining = true;
            Preferences.Remove("AgentIsland.quotaShowsRemaining");
            Preferences.Forget();
        }
    }

    private static void TestCompactQuotaAndFullMeterWording()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var window = new WindowUsage(0.03, now.AddHours(3), null) { Observed = true };
        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;
            // Settings -> Usage 完整文案保持 "{0}% left" / "剩 {0}%"，HoverCard 眉栏保持紧凑 "97%" / "3%"。
            var remainingMeter = StatusCards.MeterFor(window, L10n.Tr("5h"), showsRemaining: true, now);
            Expect(remainingMeter.Value, "97% left");
            var remainingQuota = StatusTaskRows.QuotaOf(new[] { remainingMeter }, stale: false);
            Expect(remainingQuota is not null && remainingQuota.Windows.Count == 1, "remaining quota produced");
            Expect(remainingQuota!.Windows[0].Value, "97%");
            Expect(Math.Abs((remainingQuota.Windows[0].Ratio ?? -1) - 0.97) < 0.0001, "remaining ratio is 0.97");
            Expect(Math.Abs((remainingQuota.Windows[0].Used ?? -1) - 0.03) < 0.0001, "used stays 0.03");

            var usedMeter = StatusCards.MeterFor(window, L10n.Tr("5h"), showsRemaining: false, now);
            Expect(usedMeter.Value, "3%");
            var usedQuota = StatusTaskRows.QuotaOf(new[] { usedMeter }, stale: false);
            Expect(usedQuota!.Windows[0].Value, "3%");
            Expect(Math.Abs((usedQuota.Windows[0].Ratio ?? -1) - 0.03) < 0.0001, "used ratio is 0.03");

            L10n.Current = L10n.Language.SimplifiedChinese;
            var zhMeter = StatusCards.MeterFor(window, L10n.Tr("5h"), showsRemaining: true, now);
            Expect(zhMeter.Value, "剩 97%");
            var zhQuota = StatusTaskRows.QuotaOf(new[] { zhMeter }, stale: false);
            Expect(zhQuota!.Windows[0].Value, "97%");

            var syncingMeter = new StatusMeter(L10n.Tr("Week"), "—", null, null, L10n.Tr("Awaiting sync"));
            var syncingQuota = StatusTaskRows.QuotaOf(new[] { syncingMeter }, stale: false);
            Expect(syncingQuota!.Windows[0].Value, L10n.Tr("syncing"));
            Expect(syncingQuota.Windows[0].Ratio is null, "syncing window has null ratio");
            Expect(syncingQuota.Windows[0].Used is null, "syncing window has null used");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestAgyTwoBucketFilter()
    {
        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;
            var meters = new[]
            {
                new StatusMeter(L10n.Tr("5h"), "80% left", 0.80, 0.20),
                new StatusMeter(L10n.Tr("Week"), "65% left", 0.65, 0.35),
                new StatusMeter("Claude/GPT 5h", "50% left", 0.50, 0.50),
                new StatusMeter("Claude/GPT Week", "40% left", 0.40, 0.60),
            };
            var quota = StatusTaskRows.QuotaOf(meters, stale: false);
            Expect(quota is not null && quota.Windows.Count == 2, "only primary 5h and Wk buckets appear on HoverCard");
            Expect(quota!.Windows[0].Label, "5h");
            Expect(quota.Windows[0].Value, "80%");
            Expect(quota.Windows[1].Label, "Wk");
            Expect(quota.Windows[1].Value, "65%");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestStatusQuotaWindowCompat()
    {
        var compat = new StatusQuotaWindow("5h", "32%", 0.32);
        Expect(compat.Ratio is null, "3-arg constructor leaves explicit Ratio null");
        Expect(compat.DisplayRatio is { } r && Math.Abs(r - 0.68) < 0.0001, "DisplayRatio falls back using current Remaining mode");
        var explicitRatio = compat with { Ratio = 0.32 };
        Expect(explicitRatio.DisplayRatio is { } er && Math.Abs(er - 0.32) < 0.0001, "explicit Ratio takes precedence");
    }

    private static void TestBatteryMathBoundaries()
    {
        Expect(QuotaBatteryMath.FilledCells(null), 0);
        Expect(QuotaBatteryMath.FilledCells(double.NaN), 0);
        Expect(QuotaBatteryMath.FilledCells(double.NegativeInfinity), 0);
        Expect(QuotaBatteryMath.FilledCells(double.PositiveInfinity), 10);
        Expect(QuotaBatteryMath.FilledCells(0.5, cells: 0), 0);
        Expect(QuotaBatteryMath.FilledCells(0.5, cells: -4), 0);
        Expect(QuotaBatteryMath.FilledCells(0.0), 0);
        Expect(QuotaBatteryMath.FilledCells(-0.2), 0);
        Expect(QuotaBatteryMath.FilledCells(0.01), 1);
        Expect(QuotaBatteryMath.FilledCells(0.10), 1);
        Expect(QuotaBatteryMath.FilledCells(0.11), 1);
        Expect(QuotaBatteryMath.FilledCells(0.50), 5);
        Expect(QuotaBatteryMath.FilledCells(0.78), 8);
        Expect(QuotaBatteryMath.FilledCells(0.97), 10);
        Expect(QuotaBatteryMath.FilledCells(1.0), 10);
        Expect(QuotaBatteryMath.FilledCells(1.2), 10);

        Expect(QuotaBatteryMath.ClassicFillWidth(null, 56.0), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(double.NaN, 56.0), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(double.NegativeInfinity, 56.0), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(double.PositiveInfinity, 56.0), 56.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.5, 0.0), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.5, -10.0), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.5, double.NaN), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.5, double.PositiveInfinity), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.01, 56.0, double.NaN), 1.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.0, 56.0), 0.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.01, 56.0), 4.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(0.50, 56.0), 28.0);
        Expect(QuotaBatteryMath.ClassicFillWidth(1.0, 56.0), 56.0);

        // StatusTaskRows 与 StatusQuotaWindow 面对 NaN / Infinity 坏值绝不产出 "NaN%"。
        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;
            var nanShown = StatusTaskRows.QuotaOf(new[] { new StatusMeter(L10n.Tr("5h"), "—", double.NaN, 0.42) }, stale: false);
            Expect(nanShown is not null && nanShown.Windows[0].Value == "42%", "NaN Shown falls back to finite Used without NaN%");
            var nanUsedNoReset = StatusTaskRows.QuotaOf(new[] { new StatusMeter(L10n.Tr("5h"), "—", double.NaN, double.NaN) }, stale: false);
            Expect(nanUsedNoReset is null, "NaN Used without reset is omitted");
            var nanUsedWithReset = StatusTaskRows.QuotaOf(new[] { new StatusMeter(L10n.Tr("5h"), "—", double.NaN, double.PositiveInfinity, "Awaiting sync") }, stale: false);
            Expect(nanUsedWithReset is not null && nanUsedWithReset.Windows[0].Value == "syncing" && nanUsedWithReset.Windows[0].Ratio is null,
                "non-finite Used with reset falls back to syncing");
            var badWin = new StatusQuotaWindow("5h", "—", double.NaN) { Ratio = double.NaN };
            Expect(badWin.DisplayRatio is null, "NaN Ratio and Used yield null DisplayRatio");
            Expect(!QuotaBatteryMath.IsCritical(double.NaN), "NaN is not critical");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestCriticalThreshold()
    {
        Expect(!QuotaBatteryMath.IsCritical(null), "null used does not warn");
        Expect(!QuotaBatteryMath.IsCritical(0.89), "11% remaining (0.89 used) does not warn");
        Expect(QuotaBatteryMath.IsCritical(0.90), "10% remaining (0.90 used) warns");
        Expect(QuotaBatteryMath.IsCritical(1.0), "0% remaining (1.0 used) warns");

        var remainingOk = new StatusQuotaWindow("5h", "11%", 0.89) { Ratio = 0.11 };
        var remainingCrit = new StatusQuotaWindow("5h", "10%", 0.90) { Ratio = 0.10 };
        var usedCrit = new StatusQuotaWindow("5h", "90%", 0.90) { Ratio = 0.90 };
        Expect(!remainingOk.Warn, "11% remaining is not critical");
        Expect(remainingCrit.Warn, "10% remaining is critical");
        Expect(usedCrit.Warn, "90% used is critical");
    }

    private static void TestContentKeySensitivity()
    {
        var baseCard = new StatusCard(DisplayProvider.Claude, "Claude", "Idle", null, null,
            Array.Empty<StatusMeter>(), null, Array.Empty<StatusPhrase>())
        {
            Quota = new StatusQuota(new[] { new StatusQuotaWindow("5h", "50%", 0.50) { Ratio = 0.50 } }, Stale: false),
        };
        var k1 = HoverCardContentKey.Create(new[] { (baseCard, 0xD97757u) }, false, true, 1.0);
        var flippedRatio = baseCard with
        {
            Quota = new StatusQuota(new[] { new StatusQuotaWindow("5h", "50%", 0.50) { Ratio = 0.51 } }, Stale: false),
        };
        var k2 = HoverCardContentKey.Create(new[] { (flippedRatio, 0xD97757u) }, false, true, 1.0);
        Expect(k1 != k2, "changing quota ratio triggers hover card rebuild");

        var p1 = new HoverCardPanel(baseCard.Quota, "Claude", null, 0xD97757u);
        var p2 = new HoverCardPanel(baseCard.Quota, "Claude", null, 0xE8916Eu);
        var pk1 = HoverCardContentKey.Create(new[] { (baseCard, 0xD97757u) }, false, true, 1.0, p1);
        var pk2 = HoverCardContentKey.Create(new[] { (baseCard, 0xD97757u) }, false, true, 1.0, p2);
        Expect(pk1 != pk2, "changing panel pinned swatch triggers hover card rebuild");
    }
}
