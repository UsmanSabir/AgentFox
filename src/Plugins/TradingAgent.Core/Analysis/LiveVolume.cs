using TradingAgent.Research;

namespace TradingAgent.Analysis;

/// <summary>What a part-day volume figure can honestly say at this point in the session.</summary>
public enum LiveVolumeState
{
    /// <summary>Too little of the session has run for a pace to mean anything.</summary>
    TooEarly,

    /// <summary>Today's volume so far, paced to a whole day.</summary>
    OnPace,

    /// <summary>Every session of the day has ended: the figure is the whole day's.</summary>
    DayComplete,

    /// <summary>How far through the session we are could not be read; no ratio is given.</summary>
    Unknown
}

/// <summary>
/// Today's volume compared fairly with whole days. See <see cref="LiveVolume.Read"/>.
/// </summary>
public sealed record LiveVolumeReading(
    long SoFar,
    long? SettledAverage,
    decimal? SessionProgress,
    long? Projected,
    decimal? Ratio,
    LiveVolumeState State);

/// <summary>
/// A volume ratio for the forming DAILY bar that a person can act on mid-session.
///
/// <para>
/// <b>The problem.</b> While the market is open the last daily bar is today's, and its volume is the
/// day's total SO FAR, while <see cref="TechnicalSnapshot.AverageVolume"/> is a mean of whole sessions
/// that also includes that partial bar. At 11:00 the snapshot's ratio divides about a quarter of a day
/// by a whole one, so a busy morning reads as a dead day. This reading paces today's figure by the
/// share of the day's trading time that has elapsed, and averages settled sessions only.
/// </para>
///
/// <para>
/// <b>It does not replace <see cref="TechnicalSnapshot.VolumeRatio"/>.</b> Alerts, scans and strategies
/// read that figure and are calibrated against it; this is for showing a person, alongside it.
/// </para>
///
/// <para>
/// Pure: the caller supplies the session progress (from the market calendar) and the candles.
/// </para>
/// </summary>
public static class LiveVolume
{
    /// <summary>Whole sessions averaged, as <see cref="TechnicalAnalyzer"/> averages.</summary>
    public const int AverageSessions = 30;

    /// <summary>
    /// Below this share of the day's trading time no pace is given. Pacing divides by the elapsed
    /// share, so one block trade at 09:35 would read as a hundredfold spike. The premium momentum
    /// scanner uses the same floor, so the two never disagree about whether a pace exists.
    /// </summary>
    public const decimal MinSessionProgress = 0.15m;

    /// <summary>
    /// Share of the day's trading time elapsed at <paramref name="now"/> (PKT), counting EVERY session
    /// of the day: on a Friday the morning's trading has happened even while the afternoon session
    /// runs. 0 before the first open, 1 after the last close, null when the day has no sessions.
    /// </summary>
    public static decimal? SessionProgress(
        IReadOnlyList<(TimeOnly Start, TimeOnly End)>? sessions, TimeOnly now)
    {
        if (sessions is null || sessions.Count == 0) return null;

        double total = 0, elapsed = 0;
        foreach (var (start, end) in sessions)
        {
            if (end <= start) continue;
            var length = (end - start).TotalMinutes;
            total += length;
            if (now >= end) elapsed += length;
            else if (now > start) elapsed += (now - start).TotalMinutes;
        }

        if (total <= 0) return null;
        return Math.Round((decimal)(elapsed / total), 4);
    }

    /// <summary>
    /// The reading for the last bar of <paramref name="candles"/>, or null when it does not apply: the
    /// last bar is settled (the snapshot's own ratio is already a whole day against whole days) or is
    /// an intraday bucket.
    /// </summary>
    public static LiveVolumeReading? Read(IReadOnlyList<PsxCandle> candles, decimal? sessionProgress)
    {
        if (candles.Count == 0) return null;
        var last = candles[^1];
        if (!last.IsLive || last.IsIntraday) return null;

        // Settled sessions only, then the same zero-volume filter the analyzer applies.
        var window = candles.Take(candles.Count - 1)
            .Where(b => !b.IsLive)
            .TakeLast(AverageSessions)
            .Where(b => b.Volume > 0)
            .ToList();
        long? average = window.Count == 0 ? null : (long)window.Average(b => b.Volume);

        var soFar = last.Volume;
        if (sessionProgress is not { } progress)
            return new(soFar, average, null, null, null, LiveVolumeState.Unknown);

        progress = Math.Clamp(progress, 0m, 1m);
        if (progress >= 1m)
            return new(soFar, average, progress, soFar, RatioOf(soFar, average), LiveVolumeState.DayComplete);

        if (progress < MinSessionProgress)
            return new(soFar, average, progress, null, null, LiveVolumeState.TooEarly);

        var projected = (long)Math.Round(soFar / progress);
        return new(soFar, average, progress, projected, RatioOf(projected, average), LiveVolumeState.OnPace);
    }

    /// <summary>
    /// The volume ratio to report for a bar: the paced one while today's daily bar forms against a
    /// settled average (null until enough of the session has run to tell), otherwise the snapshot's own,
    /// which for a settled bar is already a whole day against whole days.
    /// </summary>
    public static decimal? FairRatio(decimal? snapshotRatio, LiveVolumeReading? reading) =>
        reading is { SettledAverage: not null } ? reading.Ratio : snapshotRatio;

    private static decimal? RatioOf(long volume, long? average) =>
        average is > 0 ? Math.Round((decimal)volume / average.Value, 2) : null;
}
