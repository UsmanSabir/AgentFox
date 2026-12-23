using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Persistence;
using TradingAgent.Research;

namespace AgentFox.ChannelTests;

/// <summary>
/// The durable FIPI/LIPI store: what is written comes back, a settled day is never replaced, a final verdict is never
/// overwritten, PSX's answer about a day survives a fresh copy of its tables, and the coverage report counts each state apart.
/// The store contract is checked on the trading database and on the in-memory store the client tests use, so the two cannot drift.
/// </summary>
[TestClass]
public sealed class InvestorFlowStoreTests
{
    private string _root = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "flow-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private SqliteTradingRepository Database()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Workspaces:0"] = _root })
            .Build();
        return new SqliteTradingRepository(
            Options.Create(new TradingAgentOptions { DatabasePath = "trading/trading.db" }),
            configuration,
            NullLogger<SqliteTradingRepository>.Instance);
    }

    private IEnumerable<(string Name, IInvestorFlowStore Store)> Stores()
    {
        yield return ("database", Database());
        yield return ("memory", new InMemoryInvestorFlowStore());
    }

    private static readonly DateOnly Day = new(2016, 9, 1);
    private static readonly DateTime FetchedAt = new(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc);

    private static IReadOnlyList<StoredFlowTable> Tables(decimal net) =>
    [
        new("loadfipisector", $$"""[{"FLSectorName":"Cement (mn$)","FLTypeNew":"FIPI","FLNetValueUSD":{{net}}}]""", 1, $"hash-{net}",
            new Dictionary<string, decimal> { ["FIPI"] = net }),
        new("loadfipi", "[]", 0, "empty", new Dictionary<string, decimal>()),
        new("loadlipi", "[]", 0, "empty", new Dictionary<string, decimal>())
    ];

    private static InvestorFlowVerdict Verdict(InvestorFlowDayState state, bool final, bool? psx = null, params string[] checks) =>
        new(state, state == InvestorFlowDayState.Quarantined ? Day.AddDays(-1) : null,
            checks.Select(c => $"{c} matched").ToList(), checks, psx, FetchedAt, final);

    [TestMethod]
    public async Task WhatIsWritten_ComesBack_TablesAndVerdict()
    {
        foreach (var (name, store) in Stores())
        {
            Assert.IsTrue(await store.SaveInvestorFlowTablesAsync(Day, FetchedAt, settled: true, Tables(0.5m)), name);
            var day = (await store.GetInvestorFlowDaysAsync(Day, Day))[Day];
            Assert.IsTrue(day.Settled, name);
            Assert.AreEqual(FetchedAt, day.FetchedUtc, name);
            Assert.IsNull(day.Verdict, name);
            var sector = day.Tables.Single(t => t.Endpoint == "loadfipisector");
            Assert.AreEqual(Tables(0.5m)[0].RowsJson, sector.RowsJson, name);
            Assert.AreEqual("hash-0.5", sector.ContentHash, name);
            Assert.AreEqual(0.5m, sector.NetByType["FIPI"], name);
            Assert.AreEqual(0, (await store.GetInvestorFlowVerdictsAsync(Day, Day)).Count, $"{name}: not judged yet");

            await store.SaveInvestorFlowVerdictAsync(Day, Verdict(InvestorFlowDayState.Quarantined, final: true, null,
                "loadfipisector:content-hash", "loadfipisector:net-by-type"));
            var v = (await store.GetInvestorFlowVerdictsAsync(Day, Day))[Day];
            Assert.AreEqual(InvestorFlowDayState.Quarantined, v.State, name);
            Assert.AreEqual(Day.AddDays(-1), v.RepeatOf, name);
            CollectionAssert.AreEqual(new[] { "loadfipisector:content-hash", "loadfipisector:net-by-type" }, v.Checks.ToArray(), name);
            Assert.IsTrue(v.Final, name);
        }
    }

    [TestMethod]
    public async Task AFill_IsKeptBesideItsDay_TheFirstForGood_AndSurvivesAFreshCopyOfTheTables()
    {
        foreach (var (name, store) in Stores())
        {
            var fill = new StoredFlowFill(Day, "the research service", FetchedAt, """{"foreign":{"data":[]},"local":{"data":[]}}""");
            await store.SaveInvestorFlowFillAsync(fill);
            Assert.AreEqual(0, (await store.GetInvestorFlowDaysAsync(Day, Day)).Count, $"{name}: a fill needs its day");

            await store.SaveInvestorFlowTablesAsync(Day, FetchedAt, settled: false, Tables(0.5m));
            await store.SaveInvestorFlowVerdictAsync(Day, Verdict(InvestorFlowDayState.Quarantined, final: false));
            await store.SaveInvestorFlowFillAsync(fill);
            await store.SaveInvestorFlowFillAsync(fill with { Source = "another", RawJson = "{}" });
            // A fresh copy of the main source's tables leaves the fill where it was.
            await store.SaveInvestorFlowTablesAsync(Day, FetchedAt.AddHours(1), settled: true, Tables(0.5m));

            var day = (await store.GetInvestorFlowDaysAsync(Day, Day))[Day];
            Assert.AreEqual(fill, day.Fill, $"{name}: the first fill, for good");
            Assert.AreEqual(3, day.Tables.Count, $"{name}: the main source's tables stay as they are");
        }
    }

    [TestMethod]
    public async Task ASettledDay_IsNeverReplaced_AndAFinalVerdictNeverOverwritten()
    {
        foreach (var (name, store) in Stores())
        {
            await store.SaveInvestorFlowTablesAsync(Day, FetchedAt, settled: true, Tables(0.5m));
            await store.SaveInvestorFlowVerdictAsync(Day, Verdict(InvestorFlowDayState.Valid, final: true));

            Assert.IsFalse(await store.SaveInvestorFlowTablesAsync(Day, FetchedAt.AddDays(1), settled: true, Tables(9m)), name);
            await store.SaveInvestorFlowVerdictAsync(Day, Verdict(InvestorFlowDayState.Absent, final: false, psx: true));

            var day = (await store.GetInvestorFlowDaysAsync(Day, Day))[Day];
            Assert.AreEqual("hash-0.5", day.Tables.Single(t => t.Endpoint == "loadfipisector").ContentHash, name);
            Assert.AreEqual(FetchedAt, day.FetchedUtc, name);
            Assert.AreEqual(InvestorFlowDayState.Valid, day.Verdict!.State, name);
        }
    }

    [TestMethod]
    public async Task AnUnsettledDay_IsReplacedWithItsVerdictCleared_ButPsxsAnswerIsKept()
    {
        foreach (var (name, store) in Stores())
        {
            await store.SaveInvestorFlowTablesAsync(Day, FetchedAt, settled: false, Tables(0m));
            await store.SaveInvestorFlowVerdictAsync(Day, Verdict(InvestorFlowDayState.Absent, final: false, psx: true));

            Assert.IsTrue(await store.SaveInvestorFlowTablesAsync(Day, FetchedAt.AddHours(1), settled: false, Tables(0.25m)), name);
            var day = (await store.GetInvestorFlowDaysAsync(Day, Day))[Day];
            Assert.AreEqual("hash-0.25", day.Tables.Single(t => t.Endpoint == "loadfipisector").ContentHash, name);
            Assert.IsNull(day.Verdict, $"{name}: a fresh copy is judged afresh");
            Assert.AreEqual(true, day.PsxTraded, $"{name}: a past session's trading does not change");
        }
    }

    [TestMethod]
    public async Task EachTable_RecordsItsPartInTheVerdict()
    {
        var store = Database();
        await store.SaveInvestorFlowTablesAsync(Day, FetchedAt, settled: true, Tables(0.5m));
        await store.SaveInvestorFlowVerdictAsync(Day, Verdict(InvestorFlowDayState.Quarantined, final: true, null, "loadfipisector:net-by-type"));

        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "trading", "trading.db")}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT endpoint, verdict FROM investor_flow_tables WHERE session_date = '2016-09-01' ORDER BY endpoint";
        var parts = new Dictionary<string, string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) parts[reader.GetString(0)] = reader.GetString(1);

        Assert.AreEqual("repeat", parts["loadfipisector"]);
        Assert.AreEqual("empty", parts["loadfipi"]);
        Assert.AreEqual("empty", parts["loadlipi"]);
    }

    [TestMethod]
    public async Task TheDatabase_OutlivesTheProcess()
    {
        await Database().SaveInvestorFlowTablesAsync(Day, FetchedAt, settled: true, Tables(0.5m));
        SqliteConnection.ClearAllPools();

        var reopened = (await Database().GetInvestorFlowDaysAsync(Day.AddDays(-5), Day.AddDays(5))).Single();

        Assert.AreEqual(Day, reopened.Key);
        Assert.IsTrue(reopened.Value.HasRows);
    }

    [TestMethod]
    public void Settlement_CountsPsxCalendarDaysFromTheDayToTheFetch()
    {
        var day = new DateOnly(2026, 12, 3);
        // 2026-12-09 19:00 UTC is already 10 Dec in Karachi.
        Assert.IsFalse(InvestorFlowSettlement.IsSettled(day, new DateTime(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc), 7));
        Assert.IsTrue(InvestorFlowSettlement.IsSettled(day, new DateTime(2026, 12, 9, 19, 30, 0, DateTimeKind.Utc), 7));
    }

    [TestMethod]
    public void Coverage_CountsEachStateApart_LeavesHolidaysOut_AndRatesQuarantineByYear()
    {
        DateOnly D(int y, int m, int d) => new(y, m, d);
        InvestorFlowVerdict V(InvestorFlowDayState s) => new(s, s == InvestorFlowDayState.Quarantined ? D(2016, 12, 1) : null, [], [], null, FetchedAt, true);
        var days = new[] { D(2016, 12, 1), D(2016, 12, 2), D(2016, 12, 5), D(2016, 12, 6), D(2017, 1, 2), D(2017, 1, 3), D(2017, 1, 4) };
        var verdicts = new Dictionary<DateOnly, InvestorFlowVerdict>
        {
            [D(2016, 12, 1)] = V(InvestorFlowDayState.Valid),
            [D(2016, 12, 2)] = V(InvestorFlowDayState.Quarantined),
            [D(2016, 12, 5)] = V(InvestorFlowDayState.Absent),
            [D(2016, 12, 6)] = V(InvestorFlowDayState.Closed),
            [D(2017, 1, 2)] = V(InvestorFlowDayState.Valid),
            [D(2017, 1, 3)] = V(InvestorFlowDayState.Pending)
            // 4 Jan 2017: never read.
        };

        var c = InvestorFlowCoverage.Count(D(2016, 12, 1), D(2017, 1, 4), days, verdicts);

        Assert.AreEqual(7, c.CalendarTradingDays);
        Assert.AreEqual(1, c.Closed);
        Assert.AreEqual(6, c.TradingDays, "a holiday the calendar missed is not a trading day");
        Assert.AreEqual((2, 1, 1, 1, 1), (c.Valid, c.Quarantined, c.Absent, c.Pending, c.Unread));
        Assert.AreEqual(33.33m, c.QuarantineRatePercent, "quarantined ÷ (valid + quarantined)");
        CollectionAssert.AreEqual(new[] { D(2016, 12, 5) }, c.AbsentDays.ToArray());
        var y2016 = c.Years.Single(y => y.Year == 2016);
        Assert.AreEqual((3, 50m), (y2016.TradingDays, y2016.QuarantineRatePercent!.Value));
        Assert.AreEqual(0m, c.Years.Single(y => y.Year == 2017).QuarantineRatePercent);
        StringAssert.StartsWith(c.Headline, "2016-12-01 to 2017-01-04: 6 trading days. 2 valid, 1 quarantined (33.33% of the days with figures), 1 absent, 1 pending, 1 unread; 1 more weekday was a holiday.");
    }
}
