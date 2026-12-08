using TradingAgent.Analysis;
using TradingAgent.Research;

namespace AgentFox.ChannelTests;

/// <summary>
/// The chart plots <see cref="IndicatorSeries"/> while the text beside it quotes
/// <see cref="TechnicalAnalyzer"/>'s snapshot. Those are two implementations of the same formulas, so
/// these tests pin them together: the last element of each series must equal the snapshot's scalar
/// value. Without that, the chart could draw one story while the numbers tell another — and the
/// discrepancy would be invisible until someone traded on it.
/// </summary>
[TestClass]
public sealed class IndicatorSeriesTests
{
    [TestMethod]
    public void SmaAndRsiSeries_EndOnTheSnapshotValues()
    {
        var candles = Series(120);
        var snapshot = TechnicalAnalyzer.Analyze("TEST", candles, new TechnicalOptions());
        var closes = IndicatorSeries.Closes(candles);

        Assert.AreEqual(snapshot.Sma20, IndicatorSeries.Sma(closes, 20)[^1], "SMA20 must agree.");
        Assert.AreEqual(snapshot.Sma50, IndicatorSeries.Sma(closes, 50)[^1], "SMA50 must agree.");
        Assert.AreEqual(snapshot.Rsi14, IndicatorSeries.Rsi(closes, 14)[^1], "RSI(14) must agree.");
    }

    [TestMethod]
    public void Series_AreBarAlignedAndNullUntilComputable()
    {
        var closes = IndicatorSeries.Closes(Series(30));

        var sma20 = IndicatorSeries.Sma(closes, 20);
        Assert.AreEqual(closes.Count, sma20.Length, "A series must be index-aligned with its bars.");
        Assert.IsNull(sma20[18], "SMA20 cannot exist before 20 closes.");
        Assert.IsNotNull(sma20[19], "SMA20 must appear exactly at the 20th close.");

        // Wilder's RSI needs period+1 closes to have `period` deltas, so its first value is at index 14.
        var rsi = IndicatorSeries.Rsi(closes, 14);
        Assert.IsNull(rsi[13]);
        Assert.IsNotNull(rsi[14]);
    }

    [TestMethod]
    public void Sma_IsAWindowedMeanNotACumulativeOne()
    {
        // A running sum that forgets to subtract the leaving element still looks plausible on trending
        // data, so this uses a step: the mean of the last 3 must ignore the early values entirely.
        decimal[] closes = [1m, 1m, 1m, 10m, 10m, 10m];
        var sma = IndicatorSeries.Sma(closes, 3);

        Assert.AreEqual(1m, sma[2]);
        Assert.AreEqual(10m, sma[5]);
    }

    [TestMethod]
    public void Rsi_IsOneHundredWhenNothingFalls()
    {
        var closes = Enumerable.Range(0, 40).Select(i => 100m + i).ToList();
        Assert.AreEqual(100m, IndicatorSeries.Rsi(closes, 14)[^1],
            "An unbroken advance has no average loss; the formula must not divide by zero.");
    }

    [TestMethod]
    public void RsiWithHistory_IsTheFullSeriesSlicedToTheBarsShown()
    {
        var bars = Series(300);
        var full = IndicatorSeries.Rsi(IndicatorSeries.Closes(bars), 14);
        var shown = IndicatorSeries.RsiWithHistory(bars, 60, 14);

        Assert.AreEqual(60, shown.Length);
        CollectionAssert.AreEqual(full[^60..], shown);
        Assert.IsTrue(shown.All(v => v is not null), "warmed up by the history, the line starts at the first bar shown");

        // A 200-bar history agrees with a 300-bar one to the cent; the 60-bar window alone need not.
        var from200 = IndicatorSeries.RsiWithHistory(bars.TakeLast(200).ToList(), 60, 14);
        CollectionAssert.AreEqual(shown, from200);

        // Asking for more bars than exist returns what exists, aligned.
        Assert.AreEqual(10, IndicatorSeries.RsiWithHistory(bars.Take(10).ToList(), 60, 14).Length);
    }

    [TestMethod]
    public void RsiTraded_ANoVolumeBarIsNotASession()
    {
        var bars = Series(80);
        // Day 50 carried forward with no trades, at a price that would move the RSI if it counted.
        var carried = bars[50] with { Close = bars[50].Close + 9m, Volume = 0 };
        var withGap = bars.Take(50).Append(carried).Concat(bars.Skip(51)).ToList();

        var rsi = IndicatorSeries.RsiTraded(withGap, 14);
        var traded = IndicatorSeries.Rsi(IndicatorSeries.Closes(withGap.Where(b => b.Volume > 0)), 14);

        Assert.AreEqual(withGap.Count, rsi.Length, "aligned bar for bar");
        Assert.AreEqual(rsi[49], rsi[50], "the no-trade day repeats the value before it");
        Assert.AreEqual(traded[^1], rsi[^1], "and the line is the traded days' RSI");
    }

    [TestMethod]
    public void RsiTraded_ASeriesWithNoVolumeAtAllUsesEveryBar()
    {
        // A feed that dropped its volume column reads 0 everywhere: unknown, so nothing is skipped rather than everything.
        var bars = Series(40).Select(b => b with { Volume = 0 }).ToList();
        CollectionAssert.AreEqual(IndicatorSeries.Rsi(IndicatorSeries.Closes(bars), 14), IndicatorSeries.RsiTraded(bars, 14));
    }

    [TestMethod]
    public void Ema_IsSeededWithTheSimpleAverageThenStepped()
    {
        decimal[] closes = [10m, 11m, 12m, 13m, 20m];
        var ema = IndicatorSeries.Ema(closes, 3);

        Assert.IsNull(ema[1], "no EMA3 before three closes");
        Assert.AreEqual(11m, ema[2], "seeded with the average of the first three");
        Assert.AreEqual(12m, ema[3], "11 + (13 - 11) x 2/4");
        Assert.AreEqual(16m, ema[4], "12 + (20 - 12) x 2/4");
        Assert.IsTrue(IndicatorSeries.Ema([1m, 2m], 3).All(v => v is null));
    }

    [TestMethod]
    public void EmaWithHistory_IsTheTradedSeriesSlicedToTheBarsShown()
    {
        var bars = Series(300);
        var carried = bars[250] with { Close = bars[250].Close + 9m, Volume = 0 };
        var withGap = bars.Take(250).Append(carried).Concat(bars.Skip(251)).ToList();

        var shown = IndicatorSeries.EmaWithHistory(withGap, 60, 50);
        var traded = IndicatorSeries.Ema(IndicatorSeries.Closes(withGap.Where(b => b.Volume > 0)), 50);

        Assert.AreEqual(60, shown.Length);
        Assert.IsTrue(shown.All(v => v is not null), "warmed up by the history, the line starts at the first bar shown");
        Assert.AreEqual(traded[^1], shown[^1], "the line is the traded days' EMA");
        Assert.AreEqual(shown[249 - 240], shown[250 - 240], "the no-trade day repeats the value before it");
    }

    [TestMethod]
    public void TrendLabel_ReadsTheEmasByTheSmaRule()
    {
        Assert.AreEqual("pulling back (price < EMA20, EMA20 > EMA50)", TechnicalAnalyzer.TrendLabel(9m, 10m, 8m, "EMA"));
        Assert.AreEqual("uptrend (price > SMA20 > SMA50)", TechnicalAnalyzer.TrendLabel(11m, 10m, 8m));
        Assert.AreEqual("below EMA20", TechnicalAnalyzer.TrendLabel(9m, 10m, null, "EMA"));
        Assert.IsNull(TechnicalAnalyzer.TrendLabel(9m, null, null, "EMA"));
    }

    [TestMethod]
    public void EmptyOrShortInput_ProducesNoValuesRatherThanThrowing()
    {
        Assert.AreEqual(0, IndicatorSeries.Sma([], 20).Length);
        Assert.AreEqual(0, IndicatorSeries.Rsi([], 14).Length);
        Assert.IsTrue(IndicatorSeries.Rsi([1m, 2m, 3m], 14).All(v => v is null));
    }

    /// <summary>A deterministic zig-zag with drift — enough movement for RSI to be meaningful.</summary>
    private static List<PsxCandle> Series(int count)
    {
        var start = new DateOnly(2026, 1, 5);
        var bars = new List<PsxCandle>(count);
        for (var i = 0; i < count; i++)
        {
            var close = 100m + i * 0.4m + (i % 7 - 3) * 1.3m;
            bars.Add(new PsxCandle
            {
                Symbol = "TEST",
                Date = start.AddDays(i),
                Open = close - 0.5m,
                High = close + 1.2m,
                Low = close - 1.4m,
                Close = close,
                Volume = 50_000 + i * 100
            });
        }
        return bars;
    }
}
