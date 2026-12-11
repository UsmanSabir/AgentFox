using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Persistence;
using TradingAgent.Watchlist;

namespace AgentFox.ChannelTests;

/// <summary>
/// Covers the split between what may be WATCHED and what may be TRADED.
///
/// AllowedSymbols mode keeps watchlist edits monitoring-only. Watchlist mode intentionally makes the
/// same edits authoritative for execution, while the risk engine and every other gate remain intact.
/// </summary>
[TestClass]
public sealed class WatchlistUniverseTests
{
    [TestMethod]
    public async Task Watchlist_SeedsFromAllowedSymbolsOnce()
    {
        using var env = TestEnv.Create(["OGDC", "LUCK"]);

        await env.Universe.SeedIfNeededAsync();
        var seeded = await env.Repository.GetWatchlistAsync();

        CollectionAssert.AreEquivalent(
            new[] { "OGDC", "LUCK" }, seeded.Entries.Select(e => e.Symbol).ToArray());
        Assert.IsTrue(seeded.Entries.All(e => e.Source == "seed"));
        Assert.IsNotNull(seeded.SeededUtc);

        // A user removes a seeded symbol; seeding must not put it back, or a deliberate removal would
        // silently undo itself on the next call.
        Assert.IsTrue(await env.Repository.RemoveWatchlistSymbolAsync("LUCK"));
        await env.Universe.SeedIfNeededAsync();

        var after = await env.Repository.GetWatchlistAsync();
        CollectionAssert.AreEqual(new[] { "OGDC" }, after.Entries.Select(e => e.Symbol).ToArray());
    }

    [TestMethod]
    public async Task AddingToWatchlist_WidensMonitoringButNeverExecution()
    {
        using var env = TestEnv.Create(["OGDC"]);

        Assert.IsTrue(await env.Repository.AddWatchlistSymbolAsync("HBL", "user"));
        env.Universe.Invalidate();

        var monitoring = await env.Universe.ForMonitoringAsync();
        CollectionAssert.Contains(monitoring.ToArray(), "HBL", "A watched symbol must be monitored.");

        var execution = await env.Universe.ForExecutionAsync();
        CollectionAssert.DoesNotContain(execution.ToArray(), "HBL",
            "Watchlist edits must never widen the tradable universe.");
        CollectionAssert.AreEqual(new[] { "OGDC" }, execution.ToArray());

        Assert.IsFalse(await env.Universe.IsTradableAsync("HBL"));
        Assert.IsTrue(await env.Universe.IsTradableAsync("ogdc"), "Tradability is case-insensitive.");
    }

    [TestMethod]
    public async Task ArchiveUniverse_IncludesWatchlistUnlessDisabled()
    {
        using var env = TestEnv.Create(["OGDC"]);
        await env.Repository.AddWatchlistSymbolAsync("HBL", "user");
        env.Universe.Invalidate();

        // On by default: a watched symbol needs the same deep daily history as a tradable one, or its
        // weekly levels cannot be computed at all.
        CollectionAssert.Contains((await env.Universe.ForArchiveAsync()).ToArray(), "HBL");

        env.Options.Value.Watchlist.ArchiveWatchlistSymbols = false;
        env.Universe.Invalidate();
        CollectionAssert.DoesNotContain((await env.Universe.ForArchiveAsync()).ToArray(), "HBL");
    }

    [TestMethod]
    public async Task Reset_RestoresConfiguredListAndDiscardsUserEdits()
    {
        using var env = TestEnv.Create(["OGDC", "LUCK"]);
        await env.Universe.SeedIfNeededAsync();

        await env.Repository.AddWatchlistSymbolAsync("HBL", "user");
        await env.Repository.RemoveWatchlistSymbolAsync("LUCK");

        var seed = env.Universe.ConfiguredAllowedSymbols();
        var count = await env.Repository.ResetWatchlistAsync(seed, MonitoredUniverse.SeedHash(seed));

        Assert.AreEqual(2, count);
        var after = await env.Repository.GetWatchlistAsync();
        CollectionAssert.AreEquivalent(
            new[] { "OGDC", "LUCK" }, after.Entries.Select(e => e.Symbol).ToArray());
        Assert.AreEqual(MonitoredUniverse.SeedHash(seed), after.SeedHash);
    }

    [TestMethod]
    public async Task SeedHash_DetectsChangedAllowedSymbolsWithoutResaeding()
    {
        using var env = TestEnv.Create(["OGDC", "LUCK"]);
        await env.Universe.SeedIfNeededAsync();
        var seeded = await env.Repository.GetWatchlistAsync();
        Assert.AreEqual(env.Universe.CurrentSeedHash(), seeded.SeedHash);

        // Configuration changes underneath us. The watchlist must NOT follow it — that would discard
        // the user's edits — but the hash must now differ so the UI can offer a reset.
        env.Options.Value.AllowedSymbols = ["OGDC", "LUCK", "HBL"];
        env.Universe.Invalidate();

        Assert.AreNotEqual(env.Universe.CurrentSeedHash(), seeded.SeedHash);
        await env.Universe.SeedIfNeededAsync();
        var after = await env.Repository.GetWatchlistAsync();
        Assert.AreEqual(2, after.Entries.Count, "Re-seeding must not happen automatically.");
    }

    [TestMethod]
    public void SeedHash_IsOrderInsensitive() =>
        Assert.AreEqual(
            MonitoredUniverse.SeedHash(["OGDC", "LUCK"]),
            MonitoredUniverse.SeedHash([" luck ", "ogdc"]),
            "Hashing must ignore order and casing, or every restart would look like a config change.");

    [TestMethod]
    public async Task Add_IsIdempotentAndUpdatePreservesUnspecifiedFields()
    {
        using var env = TestEnv.Create([]);

        Assert.IsTrue(await env.Repository.AddWatchlistSymbolAsync("OGDC", "user"));
        Assert.IsFalse(await env.Repository.AddWatchlistSymbolAsync("OGDC", "user"),
            "A duplicate add must report false rather than creating a second row.");

        await env.Repository.UpdateWatchlistSymbolAsync("OGDC", alertsEnabled: false, notes: "watching");
        await env.Repository.UpdateWatchlistSymbolAsync("OGDC", alertsEnabled: null, notes: null, pinned: true);
        // Patching one field must not blank the other.
        await env.Repository.UpdateWatchlistSymbolAsync("OGDC", alertsEnabled: null, notes: "still watching");

        var entry = (await env.Repository.GetWatchlistAsync()).Entries.Single();
        Assert.IsFalse(entry.AlertsEnabled);
        Assert.IsTrue(entry.Pinned);
        Assert.AreEqual("still watching", entry.Notes);

        Assert.IsFalse(await env.Repository.UpdateWatchlistSymbolAsync("NOPE", true, null));
        Assert.IsFalse(await env.Repository.RemoveWatchlistSymbolAsync("NOPE"));
    }

    [TestMethod]
    public async Task BulkAutoTradingUpdateChangesEveryRowAndPreservesOtherPreferences()
    {
        using var env = TestEnv.Create(["OGDC", "LUCK", "HBL"]);
        await env.Universe.SeedIfNeededAsync();
        await env.Repository.UpdateWatchlistSymbolAsync(
            "HBL", alertsEnabled: false, notes: "keep me", pinned: true);

        Assert.AreEqual(3, await env.Repository.SetWatchlistAutoTradeEnabledAsync(false));
        var manual = (await env.Repository.GetWatchlistAsync()).Entries;
        Assert.IsTrue(manual.All(entry => !entry.AutoTradeEnabled));
        var hbl = manual.Single(entry => entry.Symbol == "HBL");
        Assert.IsFalse(hbl.AlertsEnabled);
        Assert.IsTrue(hbl.Pinned);
        Assert.AreEqual("keep me", hbl.Notes);

        Assert.AreEqual(3, await env.Repository.SetWatchlistAutoTradeEnabledAsync(true));
        Assert.IsTrue((await env.Repository.GetWatchlistAsync()).Entries
            .All(entry => entry.AutoTradeEnabled));
    }

    [TestMethod]
    public async Task IndexMerge_AddsOnlyMissingMembersAndNeverWidensExecution()
    {
        using var env = TestEnv.Create(["OGDC"]);
        await env.Universe.SeedIfNeededAsync();
        await env.Repository.AddWatchlistSymbolAsync("HBL", "user");

        var result = await env.Repository.ApplyWatchlistSymbolsAsync(
            ["HBL", "LUCK", "MARI"], replace: false, source: "index:KSE100");
        env.Universe.Invalidate();

        Assert.AreEqual(4, result.Total);
        Assert.AreEqual(2, result.Added);
        Assert.AreEqual(0, result.Removed);
        Assert.AreEqual(1, result.Preserved);
        CollectionAssert.AreEquivalent(
            new[] { "OGDC", "HBL", "LUCK", "MARI" },
            (await env.Repository.GetWatchlistAsync()).Entries.Select(entry => entry.Symbol).ToArray());
        CollectionAssert.AreEqual(new[] { "OGDC" }, (await env.Universe.ForExecutionAsync()).ToArray(),
            "An index preset is a monitoring edit, never an execution-universe edit.");
    }

    [TestMethod]
    public async Task WatchlistExecutionSource_FollowsAddsAndRemovals()
    {
        using var env = TestEnv.Create(
            ["OGDC"], TradingExecutionUniverseSource.Watchlist);
        await env.Universe.SeedIfNeededAsync();
        await env.Repository.AddWatchlistSymbolAsync("HBL", "user");
        await env.Repository.RemoveWatchlistSymbolAsync("OGDC");
        env.Universe.Invalidate();

        CollectionAssert.AreEqual(new[] { "HBL" }, (await env.Universe.ForExecutionAsync()).ToArray());
        Assert.IsTrue(await env.Universe.IsTradableAsync("hbl"));
        Assert.IsFalse(await env.Universe.IsTradableAsync("OGDC"),
            "A removed watchlist symbol must stop being tradable even if it remains in AllowedSymbols.");
    }

    [TestMethod]
    public async Task IndexReplace_PreservesOverlappingRowPreferences()
    {
        using var env = TestEnv.Create([]);
        await env.Repository.AddWatchlistSymbolAsync("OGDC", "user");
        await env.Repository.AddWatchlistSymbolAsync("HBL", "user");
        await env.Repository.UpdateWatchlistSymbolAsync(
            "HBL", alertsEnabled: false, notes: "keep me", pinned: true, autoTradeEnabled: false);

        var result = await env.Repository.ApplyWatchlistSymbolsAsync(
            ["HBL", "LUCK"], replace: true, source: "index:KSE30");
        var rows = (await env.Repository.GetWatchlistAsync()).Entries;

        Assert.AreEqual(2, result.Total);
        Assert.AreEqual(1, result.Added);
        Assert.AreEqual(1, result.Removed);
        Assert.AreEqual(1, result.Preserved);
        var hbl = rows.Single(entry => entry.Symbol == "HBL");
        Assert.IsTrue(hbl.Pinned);
        Assert.IsFalse(hbl.AlertsEnabled);
        Assert.IsFalse(hbl.AutoTradeEnabled);
        Assert.AreEqual("keep me", hbl.Notes);
        Assert.AreEqual("user", hbl.Source, "An overlapping row keeps its original provenance.");
        Assert.AreEqual("index:KSE30", rows.Single(entry => entry.Symbol == "LUCK").Source);
    }

    [TestMethod]
    public async Task ReorderAndPin_AreDurableAndPinnedSymbolsStayFirst()
    {
        using var env = TestEnv.Create(["OGDC", "LUCK", "HBL"]);
        await env.Universe.SeedIfNeededAsync();

        Assert.IsTrue(await env.Repository.ReorderWatchlistAsync(["HBL", "OGDC", "LUCK"]));
        Assert.IsTrue(await env.Repository.UpdateWatchlistSymbolAsync(
            "LUCK", alertsEnabled: null, notes: null, pinned: true));

        var pinned = await env.Repository.GetWatchlistAsync();
        CollectionAssert.AreEqual(
            new[] { "LUCK", "HBL", "OGDC" }, pinned.Entries.Select(e => e.Symbol).ToArray());

        Assert.IsTrue(await env.Repository.UpdateWatchlistSymbolAsync(
            "LUCK", alertsEnabled: null, notes: null, pinned: false));
        var unpinned = await env.Repository.GetWatchlistAsync();
        CollectionAssert.AreEqual(
            new[] { "HBL", "OGDC", "LUCK" }, unpinned.Entries.Select(e => e.Symbol).ToArray());

        Assert.IsFalse(await env.Repository.ReorderWatchlistAsync(["HBL", "OGDC"]),
            "A stale partial order must not silently drop or reshuffle unseen symbols.");
    }

    [TestMethod]
    public async Task MonitoringFallsBackToAllowedSymbolsWhenTheDatabaseFails()
    {
        var options = Options.Create(new TradingAgentOptions { AllowedSymbols = ["OGDC", "LUCK"] });
        var universe = new MonitoredUniverse(
            options, new ThrowingRepository(), NullLogger<MonitoredUniverse>.Instance);

        // Losing the watchlist must degrade monitoring to the configured list, not stop it.
        CollectionAssert.AreEquivalent(
            new[] { "OGDC", "LUCK" }, (await universe.ForMonitoringAsync()).ToArray());
    }

    // ── Settled-session guard ────────────────────────────────────────────────

    [TestMethod]
    [DataRow("2026-08-12T06:00:00Z", "2026-08-11")] // Wed 11:00 PKT — market open, today unsettled
    [DataRow("2026-08-12T11:00:00Z", "2026-08-11")] // Wed 16:00 PKT — closed but before settle time
    [DataRow("2026-08-12T13:00:00Z", "2026-08-12")] // Wed 18:00 PKT — past 17:30, today is final
    public async Task Backfill_OnlyTreatsSettledSessionsAsArchivable(string utc, string expected)
    {
        using var env = TestEnv.Create(["OGDC"]);
        var runner = env.CreateBackfillRunner();

        var settled = runner.LastSettledSession(DateTime.Parse(utc).ToUniversalTime());

        Assert.AreEqual(
            DateOnly.Parse(expected), settled,
            "Archiving a session before it settles stores a partial bar that the coverage marker then "
            + "prevents from ever being corrected.");
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task ClearDailyCoverageAfter_RepairsPrematurelyRecordedSessions()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var settled = new DateOnly(2026, 8, 11);
        var unsettled = new DateOnly(2026, 8, 12);

        await env.Repository.SaveNonTradingDayAsync(settled);
        // Simulates the damage: the in-progress session was recorded as covered (as an empty day, i.e.
        // indistinguishable from a holiday), which without repair is a permanent hole.
        await env.Repository.SaveNonTradingDayAsync(unsettled);

        string[] universe = ["OGDC"];
        var covered = await env.Repository.GetCoveredDailyDatesAsync(settled, unsettled, universe);
        Assert.AreEqual(2, covered.Count);

        Assert.AreEqual(1, await env.Repository.ClearDailyCoverageAfterAsync(settled));

        covered = await env.Repository.GetCoveredDailyDatesAsync(settled, unsettled, universe);
        CollectionAssert.AreEqual(new[] { settled }, covered.ToArray(),
            "Only the unsettled date's marker may be dropped, so the settled history is untouched.");
    }

    // ── Symbol-aware coverage ────────────────────────────────────────────────

    [TestMethod]
    public async Task Coverage_IsRecordedPerSymbolSoALaterSymbolIsNotSilentlySkipped()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var session = new DateOnly(2026, 8, 11);

        // The archive universe when the date was fetched. GHNI joined afterwards.
        await env.Repository.SaveDailySessionAsync(session, [Candle("OGDC", session)], ["OGDC"]);

        Assert.AreEqual(
            1, (await env.Repository.GetCoveredDailyDatesAsync(session, session, ["OGDC"])).Count,
            "The symbol the fetch was filtered to is covered.");

        Assert.AreEqual(
            0, (await env.Repository.GetCoveredDailyDatesAsync(session, session, ["OGDC", "GHNI"])).Count,
            "A date is only skippable once EVERY requested symbol has been asked for on it. Counting it "
            + "covered for a symbol added later is what left that symbol permanently starved of history.");

        // A pass targeting GHNI refetches the date, which stores the whole market for it.
        await env.Repository.SaveDailySessionAsync(
            session, [Candle("OGDC", session), Candle("GHNI", session)], ["OGDC", "GHNI"]);

        Assert.AreEqual(
            1, (await env.Repository.GetCoveredDailyDatesAsync(session, session, ["OGDC", "GHNI"])).Count,
            "Once both symbols have been requested the date is complete for the pair.");
    }

    [TestMethod]
    public async Task NonTradingDay_CountsAsCoveredForSymbolsAddedLater()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var holiday = new DateOnly(2026, 8, 14);

        await env.Repository.SaveNonTradingDayAsync(holiday);

        // A day the market was shut has nothing to fetch for anyone, ever. Requiring a per-symbol row
        // would make every holiday reappear as missing the moment a symbol is added.
        Assert.AreEqual(
            1,
            (await env.Repository.GetCoveredDailyDatesAsync(holiday, holiday, ["OGDC", "GHNI"])).Count,
            "A non-trading day is covered for every symbol, including ones added later.");

        var counts = await env.Repository.GetCoveredDailyDateCountsAsync(
            holiday, holiday, ["OGDC", "GHNI"]);
        Assert.AreEqual(1, counts["GHNI"],
            "The market-wide closure counts toward a symbol that has no rows of its own.");
    }

    [TestMethod]
    public async Task CoveredDateCounts_ReportEachSymbolsOwnShortfall()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var first = new DateOnly(2026, 8, 10);
        var second = new DateOnly(2026, 8, 11);

        await env.Repository.SaveDailySessionAsync(first, [Candle("OGDC", first)], ["OGDC"]);
        await env.Repository.SaveDailySessionAsync(
            second, [Candle("OGDC", second), Candle("GHNI", second)], ["OGDC", "GHNI"]);

        var counts = await env.Repository.GetCoveredDailyDateCountsAsync(first, second, ["OGDC", "GHNI"]);

        Assert.AreEqual(2, counts["OGDC"]);
        Assert.AreEqual(1, counts["GHNI"],
            "GHNI was only in the universe for the second session, so it is one session short — the "
            + "number a targeted backfill has to fetch.");
    }

    [TestMethod]
    public async Task SessionCoverage_SeparatesAnUnfetchedHistoryFromOneThatDoesNotExist()
    {
        using var env = TestEnv.Create(["OGDC", "NEWCO"]);

        // Ten sessions the whole universe was requested for. NEWCO listed on the last two, so the
        // exchange published no row for it on the first eight — which is the only evidence available
        // that those eight sessions are not waiting to be downloaded.
        var sessions = Enumerable.Range(0, 10)
            .Select(i => new DateOnly(2026, 8, 3).AddDays(i))
            .ToList();

        for (var i = 0; i < sessions.Count; i++)
        {
            var bars = new List<TradingAgent.Research.PsxCandle> { Candle("OGDC", sessions[i]) };
            if (i >= 8) bars.Add(Candle("NEWCO", sessions[i]));
            await env.Repository.SaveDailySessionAsync(sessions[i], bars, ["OGDC", "NEWCO"]);
        }

        var coverage = await env.Repository.GetDailySessionCoverageAsync(
            sessions[0], sessions[^1], ["OGDC", "NEWCO", "UNASKED"]);

        Assert.AreEqual(10, coverage["OGDC"].SessionsRequested);
        Assert.AreEqual(0, coverage["OGDC"].SessionsWithoutTrade,
            "OGDC traded on every session it was requested for.");

        Assert.AreEqual(10, coverage["NEWCO"].SessionsRequested);
        Assert.AreEqual(8, coverage["NEWCO"].SessionsWithoutTrade,
            "Eight requested sessions produced no bar for NEWCO, so eight sessions of its 'missing' "
            + "history are missing because it was not listed, not because nobody fetched them.");
        Assert.AreEqual(sessions[8], coverage["NEWCO"].FirstBarDate);
        Assert.AreEqual(sessions[^1], coverage["NEWCO"].LastBarDate);

        // Present with zeros rather than absent: "never asked" and "asked, and it did not trade" are
        // different answers, and only the first one is worth running a backfill for.
        Assert.AreEqual(0, coverage["UNASKED"].SessionsRequested);
        Assert.AreEqual(0, coverage["UNASKED"].SessionsWithoutTrade);
        Assert.IsNull(coverage["UNASKED"].FirstBarDate);
    }

    [TestMethod]
    public async Task SessionCoverage_IgnoresMarketHolidays()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var holiday = new DateOnly(2026, 8, 14);

        await env.Repository.SaveNonTradingDayAsync(holiday);

        var coverage = await env.Repository.GetDailySessionCoverageAsync(holiday, holiday, ["OGDC"]);

        // A shut exchange says nothing about any one symbol. Counting it as a session OGDC did not
        // trade on is how a healthy symbol would eventually be reported as a new listing.
        Assert.AreEqual(0, coverage["OGDC"].SessionsRequested);
        Assert.AreEqual(0, coverage["OGDC"].SessionsWithoutTrade);
    }

    [TestMethod]
    public async Task SaveDailySession_DoesNotClaimCoverageForAnUnsettledBar()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var session = new DateOnly(2026, 8, 11);

        var live = Candle("OGDC", session) with { IsLive = true };
        await env.Repository.SaveDailySessionAsync(session, [live], ["OGDC"]);

        Assert.AreEqual(
            0, (await env.Repository.GetCoveredDailyDatesAsync(session, session, ["OGDC"])).Count,
            "The bar was rejected as unsettled, so claiming the symbol as covered would freeze the gap "
            + "that rejection exists to avoid.");
    }

    [TestMethod]
    public async Task BulkAlertState_ChangesOnlyTheSelectedRows()
    {
        using var env = TestEnv.Create(["OGDC", "LUCK"]);
        var first = await env.Repository.SaveAlertAsync(Alert("OGDC"), new DateOnly(2026, 8, 21));
        var second = await env.Repository.SaveAlertAsync(Alert("LUCK"), new DateOnly(2026, 8, 21));

        Assert.AreEqual(1, await env.Repository.SetAlertsStateAsync(
            [first], "acknowledged", "new"));

        var rows = await env.Repository.GetAlertsAsync(limit: 10);
        Assert.AreEqual("acknowledged", rows.Single(row => row.AlertId == first).State);
        Assert.AreEqual("new", rows.Single(row => row.AlertId == second).State);

        Assert.AreEqual(2, await env.Repository.SetAlertsStateAsync(null, "dismissed"));
        Assert.IsTrue((await env.Repository.GetAlertsAsync(limit: 10))
            .All(row => row.State == "dismissed"));
    }

    [TestMethod]
    public async Task AlertRetention_PhysicallyDeletesDismissedRowsAfterTheCutoff()
    {
        using var env = TestEnv.Create(["OGDC"]);
        var id = await env.Repository.SaveAlertAsync(Alert("OGDC"), new DateOnly(2026, 8, 21));
        await env.Repository.SetAlertStateAsync(id, "dismissed");

        Assert.AreEqual(1, await env.Repository.PruneAlertsAsync(DateTime.UtcNow.AddMinutes(1)));
        Assert.AreEqual(0, (await env.Repository.GetAlertsAsync(limit: 10)).Count,
            "retention is a real DELETE; SQLite can reuse the released page space");
    }

    private static DetectedAlert Alert(string symbol) => new()
    {
        Symbol = symbol,
        Kind = AlertKind.SupportBounce,
        Severity = AlertSeverity.Medium,
        Price = 100m,
        Interval = "1D",
        Summary = $"{symbol} bounced"
    };

    [TestMethod]
    public async Task SaveDailyBars_stores_many_sessions_for_one_symbol_and_covers_each_date()
    {
        // The inverse shape of SaveDailySessionAsync, and the one a read-through archive needs: it
        // discovers a gap while serving ONE symbol and holds that symbol's whole history in hand.
        // Through the session method that is one connection and one transaction PER BAR.
        using var env = TestEnv.Create(["OGDC"]);
        var dates = new[]
        {
            new DateOnly(2026, 8, 10), new DateOnly(2026, 8, 11), new DateOnly(2026, 8, 12)
        };

        await env.Repository.SaveDailyBarsAsync("OGDC", [.. dates.Select(d => Candle("OGDC", d))]);

        var stored = await env.Repository.GetDailyBarsAsync("OGDC", 10);
        Assert.AreEqual(3, stored.Count, "every session given is stored");

        Assert.AreEqual(
            3, (await env.Repository.GetCoveredDailyDatesAsync(dates[0], dates[2], ["OGDC"])).Count,
            "each date is covered for the symbol that was actually asked for");

        Assert.AreEqual(
            0, (await env.Repository.GetCoveredDailyDatesAsync(dates[0], dates[2], ["OGDC", "GHNI"])).Count,
            "and for nobody else: claiming a date covered for a symbol never requested is what "
            + "leaves that symbol permanently starved of history");
    }

    [TestMethod]
    public async Task SaveDailyBars_refuses_a_forming_session_rather_than_freezing_it()
    {
        // An unsettled bar stored as though it had settled would be served for ever afterwards as
        // that day's final price.
        using var env = TestEnv.Create(["OGDC"]);
        var settled = new DateOnly(2026, 8, 10);
        var forming = new DateOnly(2026, 8, 11);

        await env.Repository.SaveDailyBarsAsync(
            "OGDC", [Candle("OGDC", settled), Candle("OGDC", forming) with { IsLive = true }]);

        var stored = await env.Repository.GetDailyBarsAsync("OGDC", 10);
        Assert.AreEqual(1, stored.Count);
        Assert.AreEqual(settled, stored.Single().Date, "only the settled session was archived");

        Assert.AreEqual(
            0, (await env.Repository.GetCoveredDailyDatesAsync(forming, forming, ["OGDC"])).Count,
            "and the forming date is not claimed as covered, or the gap would freeze");
    }

    [TestMethod]
    public async Task SaveDailyBars_never_lowers_a_dates_recorded_symbol_count()
    {
        // symbol_count is informational — how many bars a fetch stored — so a per-symbol write
        // naturally has 1 to report. Assigning it would rewrite a whole-market backfill's count down
        // to 1 on every date the archive happens to touch, which is how 503 dates in the live
        // database came to read 1 beside 483 actual covered symbols.
        using var env = TestEnv.Create(["OGDC", "GHNI"]);
        var session = new DateOnly(2026, 8, 10);

        await env.Repository.SaveDailySessionAsync(
            session, [Candle("OGDC", session), Candle("GHNI", session)], ["OGDC", "GHNI"]);

        await env.Repository.SaveDailyBarsAsync("OGDC", [Candle("OGDC", session)]);

        var status = await env.Repository.GetDailyArchiveStatusAsync();
        Assert.IsTrue(
            status.CoveredDates > 0,
            "the date is still covered after the per-symbol write");

        Assert.AreEqual(
            1, (await env.Repository.GetCoveredDailyDatesAsync(session, session, ["OGDC", "GHNI"])).Count,
            "and the pair's coverage survives: the per-symbol write adds, it does not replace");
    }

    private static TradingAgent.Research.PsxCandle Candle(string symbol, DateOnly date) => new()
    {
        Symbol = symbol,
        Date   = date,
        Open   = 100m,
        High   = 105m,
        Low    = 99m,
        Close  = 104m,
        Volume = 1_000
    };

    // ── Helpers ──────────────────────────────────────────────────────────────

    private sealed class TestEnv : IDisposable
    {
        public required IOptions<TradingAgentOptions> Options { get; init; }
        public required SqliteTradingRepository Repository { get; init; }
        public required MonitoredUniverse Universe { get; init; }
        public required string TempPath { get; init; }

        public static TestEnv Create(
            string[] allowedSymbols,
            TradingExecutionUniverseSource executionSource = TradingExecutionUniverseSource.AllowedSymbols)
        {
            var temp = Path.Combine(Path.GetTempPath(), $"agentfox-watchlist-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);

            var options = Microsoft.Extensions.Options.Options.Create(new TradingAgentOptions
            {
                DatabasePath = Path.Combine(temp, "trading.db"),
                AllowedSymbols = [.. allowedSymbols],
                ExecutionUniverseSource = executionSource
            });
            var repository = new SqliteTradingRepository(
                options, new ConfigurationBuilder().Build(),
                NullLogger<SqliteTradingRepository>.Instance);

            return new TestEnv
            {
                Options = options,
                Repository = repository,
                Universe = new MonitoredUniverse(
                    options, repository, NullLogger<MonitoredUniverse>.Instance),
                TempPath = temp
            };
        }

        public TradingAgent.Trading.CandleBackfillRunner CreateBackfillRunner() =>
            new(
                new TradingAgent.Research.PsxDataClient(
                    Options, NullLogger<TradingAgent.Research.PsxDataClient>.Instance),
                Repository,
                Universe,
                new PsxMarketCalendar(Options, NullLogger<PsxMarketCalendar>.Instance),
                Options,
                new StubLifetime(),
                NullLogger<TradingAgent.Trading.CandleBackfillRunner>.Instance);

        public void Dispose()
        {
            try { Directory.Delete(TempPath, recursive: true); } catch { /* temp dir */ }
        }
    }

    private sealed class StubLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    /// <summary>Repository whose watchlist reads always fail, for the degradation test.</summary>
    private sealed class ThrowingRepository : ITradingRepository
    {
        public Task RecordBrokerOrdersAsync(
            string executionId,
            IReadOnlyList<TradingAgent.Models.OrderResult> orders,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> RecordFillsAsync(
            IReadOnlyList<TradingAgent.Reconciliation.BrokerFill> fills,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RecordedFill>> GetFillsForSymbolAsync(
            string symbol,
            DateTime sinceUtc,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string> SavePersistentOrderAsync(
            TradingAgent.Trading.PersistentOrderIntent intent, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<TradingAgent.Trading.PersistentOrderIntent?> GetPersistentOrderAsync(
            string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TradingAgent.Trading.PersistentOrderIntent>> GetPersistentOrdersAsync(
            bool openOnly = true, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TradingAgent.Trading.PersistentOrderPlacement>> GetPersistentOrderPlacementsAsync(
            string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TradingAgent.Trading.PersistentOrderAttemptClaim> TryClaimPersistentOrderAttemptAsync(
            string id, DateOnly date, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TradingAgent.Trading.PersistentOrderAttemptClaim> TryClaimPersistentOrderRetryAsync(
            string id, DateOnly date, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TradingAgent.Trading.PersistentOrderAttemptClaim> TryClaimPersistentOrderAfterBreakAsync(
            string id, DateOnly date, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordPersistentOrderPlacementAsync(
            TradingAgent.Trading.PersistentOrderPlacement placement, string state, string? reason,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> SetPersistentOrderPlacementStateAsync(
            string id, string state, string? message = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> SetPersistentOrderProgressAsync(
            string id, int filled, string state, string? reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> RenumberPersistentOrderPlacementAsync(
            string placementId, string from, string to, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlySet<string>> FindOwnBrokerOrderNumbersAsync(
            IReadOnlyCollection<string> orderNumbers, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TrySetPersistentOrderStateAsync(
            string id, IReadOnlyCollection<string> expected, string state, string? reason = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<decimal?> FindHoldingQuantityBeforeAsync(
            string symbol, DateTime beforeUtc, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WatchlistSnapshot> GetWatchlistAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("database unavailable");

        public Task<bool> EnsureWatchlistSeededAsync(
            IReadOnlyList<string> seed, string seedHash, CancellationToken ct = default) =>
            throw new InvalidOperationException("database unavailable");

        public Task<string> CreateProposalAsync(string a, string b, string c, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<TradingLedgerStatus> GetStatusAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TradeProposalRecord>> GetProposalsAsync(int l = 100, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TradingExecutionRecord>> GetExecutionsAsync(int l = 100, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TradingEventRecord>> GetEventsAsync(int l = 200, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ReconciliationRunRecord>> GetReconciliationRunsAsync(int l = 100, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task RecordReconciliationAsync(
            TradingAgent.Reconciliation.BrokerReconciliationSnapshot s, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<TradingAgent.Manager.ExecutionClaim> TryBeginExecutionAsync(
            string a, string b, string c, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task CompleteExecutionAsync(string a, string b, string c, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> ResolveUnknownExecutionAsync(string a, string b, string c, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task AppendEventAsync(string a, string b, string c, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SaveDailySessionAsync(
            DateOnly d, IReadOnlyList<TradingAgent.Research.PsxCandle> b,
            IReadOnlyCollection<string> r, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task SaveDailyBarsAsync(
            string symbol,
            IReadOnlyList<TradingAgent.Research.PsxCandle> bars,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveNonTradingDayAsync(DateOnly d, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TradingAgent.Research.PsxCandle>> GetDailyBarsAsync(
            string s, int m, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlySet<DateOnly>> GetCoveredDailyDatesAsync(
            DateOnly f, DateOnly t, IReadOnlyCollection<string> y, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int>> GetCoveredDailyDateCountsAsync(
            DateOnly f, DateOnly t, IReadOnlyCollection<string> y, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, SymbolSessionCoverage>> GetDailySessionCoverageAsync(
            DateOnly f, DateOnly t, IReadOnlyCollection<string> y, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ClearDailyCoverageAfterAsync(DateOnly t, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<DailyArchiveStatus> GetDailyArchiveStatusAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task SaveIntradayBarsAsync(
            IReadOnlyList<TradingAgent.Research.PsxCandle> b, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TradingAgent.Research.PsxCandle>> GetIntradayBarsAsync(
            string s, int i, int m, DateTime? before = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> AddWatchlistSymbolAsync(string s, string src, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<WatchlistBulkApplyResult> ApplyWatchlistSymbolsAsync(
            IReadOnlyList<string> symbols, bool replace, string source, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> RemoveWatchlistSymbolAsync(string s, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> UpdateWatchlistSymbolAsync(
            string s, bool? a, string? n, bool? p = null, bool? autoTrade = null,
            CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> SetWatchlistAutoTradeEnabledAsync(
            bool autoTradeEnabled, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> ReorderWatchlistAsync(
            IReadOnlyList<string> symbols, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> ResetWatchlistAsync(
            IReadOnlyList<string> seed, string hash, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int>> GetDailyBarCountsAsync(
            IReadOnlyList<string> symbols, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, SymbolMonitorState>> GetMonitorStatesAsync(
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveMonitorStateAsync(SymbolMonitorState s, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<string> SaveAlertAsync(DetectedAlert a, DateOnly d, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> HasRecentAlertAsync(
            string s, AlertKind k, decimal? l, DateTime since, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<AlertRecord>> GetAlertsAsync(
            string? s = null, string? st = null, int limit = 100, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<AlertRecord?> GetAlertAsync(string alertId, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> SetAlertStateAsync(string id, string state, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> SetAlertsStateAsync(
            IReadOnlyCollection<string>? ids, string state, string? fromState = null,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int>> GetOpenAlertCountsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> PruneAlertsAsync(DateTime before, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<TradeProposalRecord?> GetProposalAsync(string id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TrySetProposalStateAsync(
            string id, string expected, string next, string? reason = null,
            string? executionId = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<TradeProposalRecord>> GetOpenProposalsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> PruneProposalsAsync(DateTime before, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<LedgerPruneResult> PruneExecutionsAsync(DateTime before, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> PruneReconciliationRunsAsync(DateTime before, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> PruneArmedOrdersAsync(DateTime before, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<string> SaveArmedOrderAsync(ArmedOrder order, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ArmedOrder>> GetArmedOrdersAsync(
            bool armedOnly = true, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TrySetArmedOrderStateAsync(
            string id, string expected, string next, string? reason = null,
            string? executionId = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TrySetArmedOrderTrailAsync(
            string id, decimal reference, decimal triggerPrice, bool ratchetUp,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TrySetArmedOrderTrailSkipAsync(
            string id, decimal reference, string reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TrySetArmedOrderQuantityAsync(
            string id, int quantity, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ArmedOrder>> GetArmedOrdersWatchedForPullbackAsync(
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TryRequestArmedOrderPullbackAsync(
            string id, string reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TryRearmAfterPullbackAsync(
            string id, PullbackRearm rearm, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TryEndArmedOrderPullbackAsync(
            string id, string reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TryWithdrawArmedOrderPullbackRequestAsync(
            string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> SaveProtectiveStopAsync(
            ProtectiveStop stop, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetFilledQuantityForExecutionAsync(
            string executionId, string symbol, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<ProtectiveStop>> GetProtectiveStopsAsync(
            bool openOnly = true, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TrySetProtectiveStopStateAsync(
            string id, string expected, string next, string? reason = null,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RecordProtectiveStopFillAsync(
            string id, int qty, string reason, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> RecordProtectiveStopPlacementAsync(
            string id, DateOnly session, int qty, string? orderNo, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> RecordProtectiveStopBaselineAsync(
            string id, int baseline, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> SetProtectiveStopBackstopAsync(
            string id, string? backstopArmedId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<bool> ClearProtectiveStopPlacementAsync(
            string id, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
