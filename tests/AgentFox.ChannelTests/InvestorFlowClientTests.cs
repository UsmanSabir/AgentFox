using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Research;

namespace AgentFox.ChannelTests;

/// <summary>
/// NCCPL's FIPI/LIPI flows, read one day at a time from SCS Trade's page methods. What matters: one day is three
/// requests and a repeat asks nothing, days not traded are never asked, a period is the sum of its days, a changed
/// site fails loudly and is not hammered, recent days are re-read while settled ones are kept, and a day the site
/// answers with an EARLIER day's figures is withheld as a gap (measured 2026-12-15: 3 Dec came back as 1 Dec).
/// All figures are invented; the shapes are the site's, captured 2026-12-13. The default site's figures depend on
/// the date, because a site answering every day identically is exactly the defect the repeat check catches.
/// </summary>
[TestClass]
public sealed class InvestorFlowClientTests
{
    // Friday 2026-12-11, 19:00 PKT: after the close, before midnight.
    private static readonly DateTimeOffset FridayEvening = new(2026, 12, 11, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly DateOnly Thursday = new(2026, 12, 10);

    private const string SectorDay = """
        {"d":[
          {"sorting":"0","FLSectorName":"Cement (mn$)","FLTypeNew":"FIPI","FLBuyVolume":2.5,"FLBuyValue":1.25,"FLSellVolume":-1.5,"FLSellValue":-0.75,"FLNetValueUSD":0.5},
          {"sorting":"1","FLSectorName":"Cement (mn$)","FLTypeNew":"MUTUAL FUNDS","FLBuyVolume":1.0,"FLBuyValue":0.4,"FLSellVolume":-2.0,"FLSellValue":-0.9,"FLNetValueUSD":-0.5}
        ]}
        """;

    private const string ForeignDay = """
        {"d":[{"FLType":"FOREIGN CORPORATES","FLMarket":"REG","FLBuyVolume":1000,"FLBuyValue":50000,"FLSellVolume":-400,"FLSellValue":-20000,"NetValue":30000}]}
        """;

    private const string LocalDay = """
        {"d":[
          {"FLType":"INDIVIDUALS","FLMarket":"REG","FLBuyVolume":3000,"FLBuyValue":90000,"FLSellVolume":-3500,"FLSellValue":-100000,"NetValue":-10000},
          {"FLType":"INDIVIDUALS","FLMarket":"FUT","FLBuyVolume":200,"FLBuyValue":8000,"FLSellVolume":0,"FLSellValue":0,"NetValue":8000}
        ]}
        """;

    private const string Nothing = """{"d":[]}""";

    /// <summary>A day number that differs for every date, so each day's figures are its own.</summary>
    private static int K(string usDate) => DateOnly.ParseExact(usDate, "MM/dd/yyyy").DayNumber % 1000;

    private static string SectorFor(int k) => $$"""
        {"d":[
          {"sorting":"0","FLSectorName":"Cement (mn$)","FLTypeNew":"FIPI","FLBuyVolume":2.5,"FLBuyValue":1.25,"FLSellVolume":-1.5,"FLSellValue":-0.75,"FLNetValueUSD":{{(k / 1000m).ToString(CultureInfo.InvariantCulture)}}},
          {"sorting":"1","FLSectorName":"Cement (mn$)","FLTypeNew":"MUTUAL FUNDS","FLBuyVolume":1.0,"FLBuyValue":0.4,"FLSellVolume":-2.0,"FLSellValue":-0.9,"FLNetValueUSD":{{(-k / 1000m).ToString(CultureInfo.InvariantCulture)}}}
        ]}
        """;

    private static string ForeignFor(int k) =>
        $$"""{"d":[{"FLType":"FOREIGN CORPORATES","FLMarket":"REG","FLBuyVolume":1000,"FLBuyValue":50000,"FLSellVolume":-400,"FLSellValue":-20000,"NetValue":{{30000 + k}}}]}""";

    private static string LocalFor(int k, bool reversed = false)
    {
        var rows = new[]
        {
            $$"""{"FLType":"INDIVIDUALS","FLMarket":"REG","FLBuyVolume":3000,"FLBuyValue":90000,"FLSellVolume":-3500,"FLSellValue":-100000,"NetValue":{{-10000 - k}}}""",
            """{"FLType":"INDIVIDUALS","FLMarket":"FUT","FLBuyVolume":200,"FLBuyValue":8000,"FLSellVolume":0,"FLSellValue":0,"NetValue":8000}"""
        };
        if (reversed) Array.Reverse(rows);
        return $"{{\"d\":[{string.Join(",", rows)}]}}";
    }

    private static string DayAnswer(string method, int k, bool reversedLocal = false) => method switch
    {
        InvestorFlowClient.SectorMethod => SectorFor(k),
        InvestorFlowClient.ForeignMethod => ForeignFor(k),
        InvestorFlowClient.LocalMethod => LocalFor(k, reversedLocal),
        _ => Nothing
    };

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class WeekdayCalendar : IMarketCalendar
    {
        public MarketStatus GetStatus(DateTime? utcNow = null) => new(false, DateTime.UtcNow, "stub");
    }

    /// <summary>Answers each page method per date; records every request's method and body.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        public ConcurrentQueue<(string Method, string Body)> Requests { get; } = new();
        public Func<string, string, (HttpStatusCode, string)> Answer { get; set; } = (method, date) => (HttpStatusCode.OK, DayAnswer(method, K(date)));

        public int AskedFor(string usDate) => Requests.Count(r => r.Body.Contains($"\"date1\":\"{usDate}\""));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.AbsolutePath.Split('/').Last();
            var body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Enqueue((method, body));
            var date = JsonDocument.Parse(body).RootElement.GetProperty("date1").GetString()!;
            var (status, json) = Answer(method, date);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static InvestorFlowClient Client(
        FakeSite site, Clock clock, bool enabled = true, IInvestorFlowStore? store = null,
        Func<DateOnly, CancellationToken, Task<bool?>>? psxTraded = null) => new(
        Options.Create(new TradingAgentOptions { InvestorFlowsEnabled = enabled, InvestorFlowsBaseUrl = "https://flows.test/" }),
        new WeekdayCalendar(),
        NullLogger<InvestorFlowClient>.Instance,
        new HttpClient(site),
        clock,
        store,
        psxTraded);

    // ── parsing ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void SectorRows_DropTheUnitFromTheName_AndCarrySellsAsPositiveAmounts()
    {
        var rows = InvestorFlowClient.ParseSectorRows(SectorDay);

        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual(new SectorInvestorFlow("Cement", "FIPI", 2.5m, 1.25m, 1.5m, 0.75m, 0.5m), rows[0]);
        Assert.AreEqual(-0.5m, rows[1].NetUsdMillions);
    }

    [TestMethod]
    public void InvestorRows_KeepTheSideAndMarket()
    {
        var rows = InvestorFlowClient.ParseInvestorRows(LocalDay, InvestorSide.Local);

        Assert.AreEqual(new InvestorTypeFlow(InvestorSide.Local, "INDIVIDUALS", "REG", 3000, 90000m, 3500, 100000m, -10000m), rows[0]);
        Assert.AreEqual("FUT", rows[1].Market);
    }

    [TestMethod]
    public void AnAnswerWithoutTheList_IsAChangedSite_NotAnEmptyDay()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => InvestorFlowClient.ParseSectorRows("""{"rows":[]}"""));
        Assert.ThrowsExactly<InvalidDataException>(() => InvestorFlowClient.ParseSectorRows(
            """{"d":[{"FLSectorName":"Cement (mn$)","FLTypeNew":"FIPI"}]}"""));
    }

    [TestMethod]
    public void SidesSerializeAsWords()
    {
        var json = JsonSerializer.Serialize(new InvestorTypeFlow(InvestorSide.Foreign, "X", "REG", 0, 0, 0, 0, 0), JsonSerializerOptions.Web);
        StringAssert.Contains(json, "\"side\":\"Foreign\"");
    }

    // ── requests ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ADayIsThreeRequestsPerDate_ForItAndTheTenTradingDaysBefore_AndARepeatAsksNothing()
    {
        var site = new FakeSite();
        var client = Client(site, new Clock(FridayEvening));

        var day = await client.GetDayAsync(Thursday);
        var asked = site.Requests.Count;
        await client.GetDayAsync(Thursday);

        Assert.IsTrue(day.Published);
        // Thursday 10 Dec and the ten weekdays before it (Wed 9 back to Thu 26 Nov), three tables each.
        Assert.AreEqual(11 * 3, asked);
        Assert.AreEqual(asked, site.Requests.Count, "a repeat asks nothing");
        var thursday = site.Requests.Where(r => r.Body == """{"date1":"12/10/2026","date2":"12/10/2026"}""").ToList();
        CollectionAssert.AreEquivalent(
            new[] { InvestorFlowClient.SectorMethod, InvestorFlowClient.ForeignMethod, InvestorFlowClient.LocalMethod },
            thursday.Select(r => r.Method).ToArray());
        Assert.AreEqual(3, site.AskedFor("11/26/2026"));
        Assert.AreEqual(0, site.AskedFor("11/25/2026"), "eleven back is past the lookback");
        Assert.AreEqual(0, site.AskedFor("11/28/2026"), "a weekend is never asked");
        Assert.AreEqual(3, day.Investors.Count);
        Assert.AreEqual(InvestorSide.Foreign, day.Investors[0].Side);
    }

    [TestMethod]
    public async Task AWeekendOrAFutureDay_IsEmptyWithoutAsking()
    {
        var site = new FakeSite();
        var client = Client(site, new Clock(FridayEvening));

        var saturday = await client.GetDayAsync(new DateOnly(2026, 12, 12));
        var monday = await client.GetDayAsync(new DateOnly(2026, 12, 14));

        Assert.IsFalse(saturday.Published);
        Assert.IsFalse(monday.Published);
        Assert.AreEqual(0, site.Requests.Count);
    }

    [TestMethod]
    public async Task APeriod_SumsItsDays_SkipsTheWeekend_AndListsADayWithNothing()
    {
        var site = new FakeSite();
        // Friday's release has not come out yet.
        var defaults = site.Answer;
        site.Answer = (method, date) => date == "12/11/2026" ? (HttpStatusCode.OK, Nothing) : defaults(method, date);
        var client = Client(site, new Clock(FridayEvening));

        // Mon 7 → Sun 13: five weekdays asked, the weekend not, Sunday past today not either; and the ten
        // weekdays before Monday (Mon 23 Nov – Fri 4 Dec), which the period's days are compared with.
        var period = await client.GetPeriodAsync(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 13));

        Assert.AreEqual((5 + 10) * 3, site.Requests.Count);
        Assert.AreEqual(4, period.Days.Count);
        CollectionAssert.AreEqual(new[] { Friday }, period.NotPublished.ToArray());
        Assert.AreEqual(0, period.Quarantined.Count);
        var ks = new[] { 7, 8, 9, 10 }.Select(d => K($"12/{d:00}/2026")).ToList();
        var cementFipi = period.SectorTotals.Single(r => r.Sector == "Cement" && r.InvestorType == "FIPI");
        Assert.AreEqual(ks.Sum(k => k / 1000m), cementFipi.NetUsdMillions);
        Assert.AreEqual(4 * 0.75m, cementFipi.SellUsdMillions);
        var individualsReg = period.InvestorTotals.Single(r => r.InvestorType == "INDIVIDUALS" && r.Market == "REG");
        Assert.AreEqual(ks.Sum(k => -10000m - k), individualsReg.NetPkr);
        Assert.AreEqual(4 * 3000L, individualsReg.BuyShares);
    }

    [TestMethod]
    public async Task APeriodLongerThanAMonth_IsRefusedBeforeAnythingIsAsked()
    {
        var site = new FakeSite();
        var client = Client(site, new Clock(FridayEvening));

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            client.GetPeriodAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 11)));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            client.GetPeriodAsync(Friday, Thursday));
        Assert.AreEqual(0, site.Requests.Count);
    }

    [TestMethod]
    public async Task TheLatestDay_LooksPastATodayNotYetPublished()
    {
        var site = new FakeSite();
        var defaults = site.Answer;
        site.Answer = (method, date) => date == "12/11/2026" ? (HttpStatusCode.OK, Nothing) : defaults(method, date);
        var client = Client(site, new Clock(FridayEvening));

        var latest = await client.GetLatestAsync();

        Assert.IsNotNull(latest.Day);
        Assert.AreEqual(Thursday, latest.Day.Date);
        Assert.AreEqual(0, latest.Quarantined.Count);
    }

    // ── a day served twice ───────────────────────────────────────────────────

    /// <summary>The 2026-12-15 shape: 3 Dec answered with 1 Dec's rows, the local table in another row order.</summary>
    private static FakeSite SiteRepeating(string copyDate, string originalDate)
    {
        var site = new FakeSite();
        site.Answer = (method, date) => (HttpStatusCode.OK,
            date == copyDate ? DayAnswer(method, K(originalDate), reversedLocal: true) : DayAnswer(method, K(date)));
        return site;
    }

    [TestMethod]
    public async Task ADayRepeatingAnEarlierDay_IsWithheldAsAGap_InNoTotalAndNotAsNothingPublished()
    {
        var site = SiteRepeating("12/03/2026", "12/01/2026");
        var client = Client(site, new Clock(FridayEvening));
        var tuesday = new DateOnly(2026, 12, 1);
        var copy = new DateOnly(2026, 12, 3);

        var period = await client.GetPeriodAsync(tuesday, new DateOnly(2026, 12, 4));

        CollectionAssert.AreEqual(new[] { tuesday, new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 4) },
            period.Days.Select(d => d.Date).ToArray(), "the original stays; the repeat is not a day of figures");
        Assert.AreEqual(0, period.NotPublished.Count, "a withheld day is a gap, not a day with nothing published");
        var q = period.Quarantined.Single();
        Assert.AreEqual(copy, q.Date);
        Assert.AreEqual(tuesday, q.RepeatOf);
        // Both checks catch it on every table, the local table's row order notwithstanding.
        foreach (var table in new[] { InvestorFlowClient.SectorMethod, InvestorFlowClient.ForeignMethod, InvestorFlowClient.LocalMethod })
        {
            Assert.IsTrue(q.Evidence.Contains($"{table}: the same rows as 2026-12-01"), string.Join(" | ", q.Evidence));
            Assert.IsTrue(q.Evidence.Contains($"{table}: the same net for every investor type as 2026-12-01"), string.Join(" | ", q.Evidence));
            CollectionAssert.IsSubsetOf(new[] { $"{table}:content-hash", $"{table}:net-by-type" }, q.Checks!.ToArray(), "which checks fired, as codes");
        }
        Assert.AreEqual(InvestorFlowDayState.Quarantined, (await client.GetDayAsync(copy)).State);
        var cementFipi = period.SectorTotals.Single(r => r.Sector == "Cement" && r.InvestorType == "FIPI");
        Assert.AreEqual(new[] { 1, 2, 4 }.Sum(d => K($"12/{d:00}/2026") / 1000m), cementFipi.NetUsdMillions,
            "the repeat counts neither as figures nor as zero: it is simply absent");

        var single = await client.GetDayAsync(copy);
        Assert.IsFalse(single.Published);
        Assert.AreEqual(0, single.Sectors.Count + single.Investors.Count, "a withheld day carries no rows to add up");
        Assert.AreEqual(tuesday, single.Quarantine!.RepeatOf);
    }

    [TestMethod]
    public async Task TheLatestDay_PassesOverAWithheldDay_AndSaysSo()
    {
        var site = SiteRepeating("12/11/2026", "12/08/2026");
        var client = Client(site, new Clock(FridayEvening));

        var latest = await client.GetLatestAsync();

        Assert.AreEqual(Thursday, latest.Day!.Date);
        Assert.AreEqual(Friday, latest.Quarantined.Single().Date);
        Assert.AreEqual(new DateOnly(2026, 12, 8), latest.Quarantined.Single().RepeatOf);
    }

    [TestMethod]
    public async Task AnEarlierDayThatCannotBeRead_WeakensTheCheck_ButDoesNotWithholdTheDay()
    {
        var site = new FakeSite();
        var defaults = site.Answer;
        site.Answer = (method, date) => date == "12/09/2026" ? (HttpStatusCode.ServiceUnavailable, "") : defaults(method, date);
        var client = Client(site, new Clock(FridayEvening));

        var day = await client.GetDayAsync(Thursday);

        Assert.IsTrue(day.Published);
        Assert.IsNull(day.Quarantine);
        await Assert.ThrowsExactlyAsync<InvestorFlowUnavailableException>(() => client.GetDayAsync(new DateOnly(2026, 12, 9)),
            "the day itself failing still fails");
    }

    [TestMethod]
    public void TheContentHash_IgnoresRowOrderFieldOrderFloatTailsAndNumbersSentAsText()
    {
        static IReadOnlyList<JsonElement> Rows(string json) =>
            JsonDocument.Parse(json).RootElement.GetProperty("d").EnumerateArray().Select(e => e.Clone()).ToList();

        var a = Rows("""{"d":[{"T":"A","N":1.1234561},{"T":"B","N":-2}]}""");
        var b = Rows("""{"d":[{"N":-2.0,"T":"B"},{"N":"1.12345609","T":" A "}]}""");
        var changed = Rows("""{"d":[{"T":"A","N":1.123457},{"T":"B","N":-2}]}""");

        Assert.AreEqual(InvestorFlowIntegrity.CanonicalHash(a), InvestorFlowIntegrity.CanonicalHash(b));
        Assert.AreNotEqual(InvestorFlowIntegrity.CanonicalHash(a), InvestorFlowIntegrity.CanonicalHash(changed));
    }

    [TestMethod]
    public void TheTotalsCheck_CatchesARepeatWhoseRowsWereRecut_AndNeedsSomethingNonZero()
    {
        static TableFingerprint Table(string hash, params (string Type, decimal Net)[] nets) =>
            new("t", 2, hash, nets.ToDictionary(n => n.Type, n => n.Net));
        var day = new DateOnly(2026, 12, 3);
        var before = new DateOnly(2026, 12, 1);

        var recut = InvestorFlowIntegrity.Check(day, [Table("new", ("X", 5m), ("Y", -5m))],
            [(before, (IReadOnlyList<TableFingerprint>)[Table("old", ("X", 5m), ("Y", -5m))])]);
        var zeros = InvestorFlowIntegrity.Check(day, [Table("new", ("X", 0m))],
            [(before, (IReadOnlyList<TableFingerprint>)[Table("old", ("X", 0m))])]);
        var later = InvestorFlowIntegrity.Check(before, [Table("old", ("X", 5m), ("Y", -5m))],
            [(day, (IReadOnlyList<TableFingerprint>)[Table("new", ("X", 5m), ("Y", -5m))])]);

        CollectionAssert.AreEqual(new[] { "t: the same net for every investor type as 2026-12-01" }, recut!.Evidence.ToArray());
        Assert.IsNull(zeros, "all-zero totals say nothing about which day they describe");
        Assert.IsNull(later, "a day is only compared with EARLIER days: the original is never the one withheld");
    }

    [TestMethod]
    public void ACopyOfACopy_NamesTheOriginal()
    {
        static TableFingerprint Same() => new("t", 1, "h", new Dictionary<string, decimal> { ["X"] = 1m });
        var q = InvestorFlowIntegrity.Check(new DateOnly(2026, 12, 5), [Same()],
        [
            (new DateOnly(2026, 12, 4), (IReadOnlyList<TableFingerprint>)[Same()]),
            (new DateOnly(2026, 12, 1), (IReadOnlyList<TableFingerprint>)[Same()])
        ]);

        Assert.AreEqual(new DateOnly(2026, 12, 1), q!.RepeatOf);
    }

    // ── failures and lifetimes ───────────────────────────────────────────────

    [TestMethod]
    public async Task AChangedSite_FailsLoudly_AndIsNotAskedAgainUntilTheFailureExpires()
    {
        var site = new FakeSite { Answer = (_, _) => (HttpStatusCode.OK, "<html>maintenance</html>") };
        var clock = new Clock(FridayEvening);
        var client = Client(site, clock);

        await Assert.ThrowsExactlyAsync<InvestorFlowUnavailableException>(() => client.GetDayAsync(Thursday));
        var asked = site.Requests.Count;
        await Assert.ThrowsExactlyAsync<InvestorFlowUnavailableException>(() => client.GetDayAsync(Thursday));
        Assert.AreEqual(asked, site.Requests.Count, "a remembered failure must not ask again");

        clock.Now += InvestorFlowClient.FailureTtl + TimeSpan.FromSeconds(1);
        await Assert.ThrowsExactlyAsync<InvestorFlowUnavailableException>(() => client.GetDayAsync(Thursday));
        Assert.IsTrue(site.Requests.Count > asked);
    }

    [TestMethod]
    public async Task ARecentDayIsReadAgain_ASettledDayIsKept()
    {
        var site = new FakeSite();
        var clock = new Clock(FridayEvening);
        var client = Client(site, clock);
        var settled = new DateOnly(2026, 12, 1);

        await client.GetDayAsync(Thursday);
        await client.GetDayAsync(settled);
        Assert.AreEqual(3, site.AskedFor("12/10/2026"));
        Assert.AreEqual(3, site.AskedFor("12/01/2026"));

        clock.Now += InvestorFlowClient.RecentDayTtl + TimeSpan.FromMinutes(1);
        await client.GetDayAsync(Thursday);
        await client.GetDayAsync(settled);

        Assert.AreEqual(6, site.AskedFor("12/10/2026"), "a recent day is asked again");
        Assert.AreEqual(3, site.AskedFor("12/01/2026"), "a settled day is kept");
        Assert.AreEqual(3, site.AskedFor("12/04/2026"), "a settled earlier day is kept too");
    }

    [TestMethod]
    public async Task SwitchedOff_ItAsksNothing()
    {
        var site = new FakeSite();
        var client = Client(site, new Clock(FridayEvening), enabled: false);

        Assert.IsFalse(client.Enabled);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.GetDayAsync(Thursday));
        Assert.AreEqual(0, site.Requests.Count);
    }
    // ── the store ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task TheEarlierDaysComeFromTheStore_SoARestartedAgentReadsADayInThreeRequests()
    {
        var site = new FakeSite();
        var store = new InMemoryInvestorFlowStore();
        await Client(site, new Clock(FridayEvening), store: store).GetDayAsync(Thursday);
        Assert.AreEqual(33, site.Requests.Count, "a cold store reads the day and the ten trading days before it");

        // A new process over the same store: Friday's ten earlier days are all stored, so only Friday is asked.
        var restarted = Client(site, new Clock(FridayEvening), store: store);
        var friday = await restarted.GetDayAsync(Friday);

        Assert.IsTrue(friday.Published);
        Assert.AreEqual(36, site.Requests.Count);
        Assert.AreEqual(3, site.AskedFor("12/11/2026"));
        Assert.AreEqual(3, site.AskedFor("12/10/2026"), "a stored earlier day is not asked again");
    }

    [TestMethod]
    public async Task AnEmptyPastDay_IsAbsentWhenPsxTraded_AHolidayWhenItDidNot_AndPendingWhenUnknown()
    {
        var site = new FakeSite();
        var defaults = site.Answer;
        site.Answer = (method, date) => date is "12/02/2026" or "12/03/2026" or "12/04/2026" or "12/11/2026"
            ? (HttpStatusCode.OK, Nothing) : defaults(method, date);
        var asked = new ConcurrentQueue<DateOnly>();
        var client = Client(site, new Clock(FridayEvening), psxTraded: (day, _) =>
        {
            asked.Enqueue(day);
            return Task.FromResult<bool?>(day.Day switch { 2 => true, 3 => false, _ => null });
        });
        var absent = new DateOnly(2026, 12, 2);
        var holiday = new DateOnly(2026, 12, 3);
        var unknown = new DateOnly(2026, 12, 4);

        var period = await client.GetPeriodAsync(new DateOnly(2026, 12, 1), Friday);

        CollectionAssert.AreEqual(new[] { absent }, period.Absent.ToArray(), "PSX traded and the source has nothing: absent");
        CollectionAssert.AreEqual(new[] { unknown, Friday }, period.NotPublished.ToArray(), "unconfirmed, and today before its release");
        Assert.IsFalse(period.Days.Any(d => d.Date == absent || d.Date == holiday || d.Date == unknown));
        Assert.IsFalse(period.Absent.Contains(holiday) || period.NotPublished.Contains(holiday), "both sources empty: a holiday, in no list");
        Assert.AreEqual(5, period.Days.Count);
        Assert.IsFalse(asked.Contains(Friday), "today's emptiness is never checked against PSX");

        var day = await client.GetDayAsync(absent);
        Assert.AreEqual(InvestorFlowDayState.Absent, day.State);
        Assert.IsFalse(day.Published);
        Assert.AreEqual(0, day.Sectors.Count + day.Investors.Count, "an absent day is not a day of zero flow");
        Assert.AreEqual(InvestorFlowDayState.Closed, (await client.GetDayAsync(holiday)).State);
        Assert.AreEqual(1, asked.Count(d => d == absent), "a settled absent day's verdict is final: PSX is not asked again");
    }

    [TestMethod]
    public async Task ASettledDayIsNeverFetchedAgain_AnUnsettledOneIsFetchedOnceMoreWhenItCanSettle()
    {
        var site = new FakeSite();
        var clock = new Clock(FridayEvening);
        var store = new InMemoryInvestorFlowStore();
        var client = Client(site, clock, store: store);

        await client.GetDayAsync(Thursday);
        Assert.IsFalse((await store.GetInvestorFlowDaysAsync(Thursday, Thursday))[Thursday].Settled, "fetched the next day: still revisable");

        clock.Now += TimeSpan.FromDays(7);
        await client.GetDayAsync(Thursday);
        Assert.AreEqual(6, site.AskedFor("12/10/2026"), "fetched once more when it can settle");
        var stored = (await store.GetInvestorFlowDaysAsync(Thursday, Thursday))[Thursday];
        Assert.IsTrue(stored.Settled);
        Assert.IsTrue(stored.Verdict!.Final);

        clock.Now += TimeSpan.FromDays(30);
        await client.GetDayAsync(Thursday);
        Assert.AreEqual(6, site.AskedFor("12/10/2026"), "a settled day is immutable");
    }

    [TestMethod]
    public async Task AStoredCopyIsServed_WhenAFreshOneCannotBeHad()
    {
        var site = new FakeSite();
        var clock = new Clock(FridayEvening);
        var client = Client(site, clock);
        await client.GetDayAsync(Thursday);

        var defaults = site.Answer;
        site.Answer = (method, date) => date == "12/10/2026" ? (HttpStatusCode.ServiceUnavailable, "") : defaults(method, date);
        clock.Now += InvestorFlowClient.RecentDayTtl + TimeSpan.FromMinutes(1);
        var day = await client.GetDayAsync(Thursday);

        Assert.AreEqual(6, site.AskedFor("12/10/2026"), "it did try");
        Assert.IsTrue(day.Published, "the stored copy, rather than a failure");
    }

    // ── the backfill ─────────────────────────────────────────────────────────

    private sealed class Lifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private static InvestorFlowBackfillRunner Runner(InvestorFlowClient client, IInvestorFlowStore store) =>
        new(client, store, new Lifetime(), NullLogger<InvestorFlowBackfillRunner>.Instance, TimeSpan.Zero, TimeSpan.Zero);

    [TestMethod]
    public async Task TheBackfill_StopsAndCarriesOn_WithoutAskingForAnyDayTwice_AndEndsOnTheCoverage()
    {
        var site = SiteRepeating("12/03/2026", "12/01/2026");
        var store = new InMemoryInvestorFlowStore();
        var client = Client(site, new Clock(FridayEvening), store: store);
        var start = new DateOnly(2026, 12, 1);

        // Stopped while 7 Dec is being read: the shared request still completes and is stored.
        using var stop = new CancellationTokenSource();
        var defaults = site.Answer;
        site.Answer = (method, date) =>
        {
            if (date == "12/07/2026") stop.Cancel();
            return defaults(method, date);
        };
        var first = await Runner(client, store).RunAsync(start, null, stop.Token);
        StringAssert.Contains(first.Message, "carries on");
        Assert.IsNull(first.Coverage);

        var second = await Runner(client, store).RunAsync(start, null);
        foreach (var date in site.Requests.Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("date1").GetString()).Distinct())
            Assert.AreEqual(3, site.AskedFor(date!), $"{date} asked once across both passes");

        var coverage = second.Coverage!;
        Assert.AreEqual(9, coverage.TradingDays);
        Assert.AreEqual(8, coverage.Valid);
        Assert.AreEqual(1, coverage.Quarantined);
        Assert.AreEqual(new DateOnly(2026, 12, 3), coverage.QuarantinedDays.Single().Date);
        Assert.AreEqual(Math.Round(100m / 9, 2), coverage.QuarantineRatePercent);
        Assert.AreEqual(2026, coverage.Years.Single().Year);
        StringAssert.Contains(coverage.Headline, "1 quarantined (11.11% of the days with figures)");

        // A third pass skips the settled days without a request and asks nothing for the rest, which are fresh.
        var asked = site.Requests.Count;
        var third = await Runner(client, store).RunAsync(start, null);
        Assert.AreEqual(4, third.DaysAlreadyVerified, "1–4 Dec: fetched seven days on or later, with settled earlier days");
        Assert.AreEqual(0, third.DaysFetched);
        Assert.AreEqual(asked, site.Requests.Count);
    }
}
