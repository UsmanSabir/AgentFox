using TradingAgent.Analysis;
using TradingAgent.Research;

namespace AgentFox.ChannelTests;

/// <summary>
/// The chart's mid-session volume figure. What matters: a part day is never divided by whole days
/// unpaced, the average never includes the part day, a pace is withheld while it would only amplify
/// noise, and a Friday's morning session still counts while the afternoon one runs.
/// </summary>
[TestClass]
public sealed class LiveVolumeTests
{
    private static readonly (TimeOnly, TimeOnly)[] MondayToThursday =
        [(new TimeOnly(9, 32), new TimeOnly(15, 30))];

    private static readonly (TimeOnly, TimeOnly)[] Friday =
    [
        (new TimeOnly(9, 17), new TimeOnly(12, 0)),
        (new TimeOnly(14, 32), new TimeOnly(16, 30))
    ];

    // ── Session progress ─────────────────────────────────────────────────────

    [TestMethod]
    public void ProgressIsTheShareOfTheDaysTradingTimeGone()
    {
        // 09:32 → 11:02 is 90 of 358 minutes.
        Assert.AreEqual(Math.Round(90m / 358m, 4),
            LiveVolume.SessionProgress(MondayToThursday, new TimeOnly(11, 2)));
    }

    [TestMethod]
    public void OnAFridayTheMorningSessionCountsWhileTheAfternoonOneRuns()
    {
        // Morning 163 minutes, afternoon 118: at 15:00, 163 + 28 of 281 have run.
        Assert.AreEqual(Math.Round(191m / 281m, 4),
            LiveVolume.SessionProgress(Friday, new TimeOnly(15, 0)));
    }

    [TestMethod]
    public void DuringTheFridayBreakProgressHoldsAtTheMorningsShare()
    {
        Assert.AreEqual(Math.Round(163m / 281m, 4),
            LiveVolume.SessionProgress(Friday, new TimeOnly(13, 0)));
    }

    [TestMethod]
    public void BeforeTheOpenIsZeroAfterTheCloseIsOneAndAClosedDayIsUnknown()
    {
        Assert.AreEqual(0m, LiveVolume.SessionProgress(MondayToThursday, new TimeOnly(9, 0)));
        Assert.AreEqual(1m, LiveVolume.SessionProgress(MondayToThursday, new TimeOnly(16, 0)));
        Assert.IsNull(LiveVolume.SessionProgress([], new TimeOnly(11, 0)));
        Assert.IsNull(LiveVolume.SessionProgress(null, new TimeOnly(11, 0)));
    }

    // ── The reading ──────────────────────────────────────────────────────────

    [TestMethod]
    public void APartDayIsPacedAgainstWholeDays()
    {
        // 30 settled days of 200,000, then 55,000 traded by a quarter of the session.
        var candles = Days(30, 200_000, liveVolume: 55_000);

        var reading = LiveVolume.Read(candles, 0.25m)!;

        Assert.AreEqual(LiveVolumeState.OnPace, reading.State);
        Assert.AreEqual(200_000, reading.SettledAverage);
        Assert.AreEqual(220_000, reading.Projected);
        Assert.AreEqual(1.10m, reading.Ratio,
            "An ordinary morning must read as an ordinary day, not as 0.27x of one.");
    }

    [TestMethod]
    public void TheAverageNeverIncludesTheFormingBar()
    {
        // A tiny part-day volume would drag an average that included it.
        var candles = Days(30, 200_000, liveVolume: 1_000);

        Assert.AreEqual(200_000, LiveVolume.Read(candles, 0.5m)!.SettledAverage);
    }

    [TestMethod]
    public void ThePaceIsWithheldBelowTheFloor()
    {
        var reading = LiveVolume.Read(Days(30, 200_000, liveVolume: 30_000), 0.05m)!;

        Assert.AreEqual(LiveVolumeState.TooEarly, reading.State);
        Assert.IsNull(reading.Ratio, "One early block trade divided by 5% of a day is not a reading.");
        Assert.IsNull(reading.Projected);
        Assert.AreEqual(30_000, reading.SoFar);
    }

    [TestMethod]
    public void AfterTheLastCloseTheFigureIsTheWholeDay()
    {
        var reading = LiveVolume.Read(Days(30, 200_000, liveVolume: 340_000), 1m)!;

        Assert.AreEqual(LiveVolumeState.DayComplete, reading.State);
        Assert.AreEqual(340_000, reading.Projected);
        Assert.AreEqual(1.70m, reading.Ratio);
    }

    [TestMethod]
    public void AnUnreadableSessionGivesNoRatio()
    {
        var reading = LiveVolume.Read(Days(30, 200_000, liveVolume: 90_000), null)!;

        Assert.AreEqual(LiveVolumeState.Unknown, reading.State);
        Assert.IsNull(reading.Ratio);
        Assert.AreEqual(90_000, reading.SoFar);
    }

    [TestMethod]
    public void ASettledLastBarNeedsNoPacing()
    {
        var candles = Days(30, 200_000, liveVolume: null);

        Assert.IsNull(LiveVolume.Read(candles, 0.5m),
            "A whole day against whole days is already a fair ratio; the snapshot's own figure stands.");
    }

    // ── The ratio a reader is given ─────────────────────────────────────────

    [TestMethod]
    public void FairRatio_WhileTheDayForms_IsThePacedOne()
    {
        // Half the day gone, 100,000 traded against a 200,000 average: 0.5× raw, 1× paced.
        var reading = LiveVolume.Read(Days(30, 200_000, liveVolume: 100_000), 0.5m);

        Assert.AreEqual(1m, LiveVolume.FairRatio(snapshotRatio: 0.5m, reading));
    }

    [TestMethod]
    public void FairRatio_TooEarly_IsUnknownRatherThanThin()
    {
        var reading = LiveVolume.Read(Days(30, 200_000, liveVolume: 10_000), 0.05m);

        Assert.IsNull(LiveVolume.FairRatio(snapshotRatio: 0.05m, reading),
            "A part-day ratio this early would read as very thin volume; it is no evidence either way.");
    }

    [TestMethod]
    public void FairRatio_ForASettledDayOrNoAverage_IsTheSnapshots()
    {
        Assert.AreEqual(1.4m, LiveVolume.FairRatio(1.4m, reading: null));

        var noHistory = LiveVolume.Read(Days(0, 0, liveVolume: 50_000), 0.5m);
        Assert.IsNull(noHistory!.SettledAverage);
        Assert.AreEqual(0.7m, LiveVolume.FairRatio(0.7m, noHistory));
    }

    private static List<PsxCandle> Days(int settled, long volume, long? liveVolume)
    {
        var start = new DateOnly(2026, 1, 5);
        var bars = Enumerable.Range(0, settled)
            .Select(i => new PsxCandle
            {
                Symbol = "TEST", Date = start.AddDays(i),
                Open = 100m, High = 101m, Low = 99m, Close = 100m, Volume = volume
            })
            .ToList();
        if (liveVolume is { } live)
            bars.Add(new PsxCandle
            {
                Symbol = "TEST", Date = start.AddDays(settled),
                Open = 100m, High = 101m, Low = 99m, Close = 100m, Volume = live, IsLive = true
            });
        return bars;
    }
}
