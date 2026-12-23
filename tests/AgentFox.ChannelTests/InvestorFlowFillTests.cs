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
/// Filling a gap from the broker's research service (docs/investor-flows.md, "Filling a gap from the research service"): a day
/// SCS repeated or left empty is served from the research service's own figures, named as such, in every total, provided they
/// are not the same repeat. Measured 2026-12-23: SCS served 1 Dec 2026 for 3 Dec, and the research service served 3 Dec's own.
/// The research rows' shape is the service's (2026-12-15); every figure is invented.
/// </summary>
[TestClass]
public sealed class InvestorFlowFillTests
{
    // Friday 2026-12-11, 19:00 PKT: after the close.
    private static readonly DateTimeOffset FridayEvening = new(2026, 12, 11, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Tuesday = new(2026, 12, 1);
    private static readonly DateOnly Copy = new(2026, 12, 3);

    private static int K(string usDate) => DateOnly.ParseExact(usDate, "MM/dd/yyyy").DayNumber % 1000;

    private static string Scs(string method, int k) => method switch
    {
        InvestorFlowClient.SectorMethod => $$"""{"d":[{"sorting":"0","FLSectorName":"Cement (mn$)","FLTypeNew":"FIPI","FLBuyVolume":2.5,"FLBuyValue":1.25,"FLSellVolume":-1.5,"FLSellValue":-0.75,"FLNetValueUSD":{{(k / 1000m).ToString(CultureInfo.InvariantCulture)}}}]}""",
        InvestorFlowClient.ForeignMethod => $$"""{"d":[{"FLType":"FOREIGN CORPORATES","FLMarket":"REG","FLBuyVolume":1000,"FLBuyValue":50000,"FLSellVolume":-400,"FLSellValue":-20000,"NetValue":{{30000 + k}}}]}""",
        InvestorFlowClient.LocalMethod => $$"""{"d":[{"FLType":"INDIVIDUALS","FLMarket":"REG","FLBuyVolume":3000,"FLBuyValue":90000,"FLSellVolume":-3500,"FLSellValue":-100000,"NetValue":{{-30000 - k}}}]}""",
        _ => """{"d":[]}"""
    };

    /// <summary>SCS, answering 3 Dec with 1 Dec's figures (the 2026-12-15 measurement).</summary>
    private sealed class Site : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.AbsolutePath.Split('/').Last();
            var body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Enqueue(body);
            var date = JsonDocument.Parse(body).RootElement.GetProperty("date1").GetString()!;
            var k = date == "12/03/2026" ? K("12/01/2026") : K(date);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Scs(method, k), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FakeFill(Func<DateOnly, string?> answer) : IInvestorFlowFillSource
    {
        public ConcurrentQueue<DateOnly> Asked { get; } = new();
        public string Name => "the research service (test)";
        public Task<string?> GetRawDayAsync(DateOnly day, CancellationToken ct = default) { Asked.Enqueue(day); return Task.FromResult(answer(day)); }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class WeekdayCalendar : IMarketCalendar
    {
        public MarketStatus GetStatus(DateTime? utcNow = null) => new(false, DateTime.UtcNow, "stub");
    }

    private static InvestorFlowClient Client(Clock clock, IInvestorFlowFillSource? fill, IInvestorFlowStore? store = null) => new(
        Options.Create(new TradingAgentOptions { InvestorFlowsEnabled = true, InvestorFlowsBaseUrl = "https://flows.test/" }),
        new WeekdayCalendar(), NullLogger<InvestorFlowClient>.Instance, new HttpClient(new Site()), clock, store, null, fill);

    private static string Row(string client, bool foreign, string sector, string market, decimal buyVal, decimal sellVal, decimal usd,
        decimal buyVol = 1000, decimal sellVol = 800) =>
        $$"""{"date":"2026-12-03","market":"{{market}}","client":"{{client}}","sector":"{{sector}}","sector_code":"S0005","buy_vol":{{buyVol}},"buy_val":{{buyVal}},"sell_vol":{{-sellVol}},"sell_val":{{-sellVal}},"net_vol":{{buyVol - sellVol}},"net_val":{{buyVal - sellVal}},"usd":{{usd}},"is_foreign":{{(foreign ? "true" : "false")}}}""";

    /// <summary>The research service's answer for a day: two foreign kinds in Cement (one on two boards), individuals and mutual funds.</summary>
    private static string Research(decimal scale = 1m) => Raw(
        [Row("Foreign Corporates", true, "Cement", "REG", 300000 * scale, 100000 * scale, 720 * scale),
         Row("Overseas Pakistani", true, "Cement", "REG", 50000 * scale, 0, 180 * scale),
         Row("Overseas Pakistani", true, "Cement", "NDM", 10000 * scale, 0, 36 * scale)],
        [Row("INDIVIDUALS", false, "Cement", "REG", 100000 * scale, 300000 * scale, -720 * scale),
         Row("MUTUAL FUNDS", false, "Commercial Banks", "BNB", 0, 60000 * scale, -216 * scale)]);

    /// <summary>The fill source's answer: the service's two answers, as ResearchFlowFillSource joins them.</summary>
    private static string Raw(string[] foreign, string[] local) =>
        """{"foreign":{"status":"ok","message":"","data":[""" + string.Join(",", foreign) + "]},"
        + "\"local\":{\"status\":\"ok\",\"message\":\"\",\"data\":[" + string.Join(",", local) + "]}}";

    // ── the rows ─────────────────────────────────────────────────────────────

    [TestMethod]
    public void ResearchRows_BecomeTheMainSourcesRows_ForeignAsOneSectorLine_UsdAtTheDaysOwnRate()
    {
        var (sectors, investors) = InvestorFlowFill.Parse(Research());

        // Per type and market, in rupees: the two Overseas Pakistani boards stay apart, as SCS's market tables keep them.
        Assert.AreEqual(5, investors.Count);
        Assert.AreEqual(new InvestorTypeFlow(InvestorSide.Foreign, "FOREIGN CORPORATES", "REG", 1000, 300000m, 800, 100000m, 200000m), investors[0]);
        Assert.AreEqual(InvestorSide.Local, investors.Single(r => r.InvestorType == "INDIVIDUALS").Side);
        Assert.AreEqual(2, investors.Count(r => r.InvestorType == "OVERSEAS PAKISTANI"));

        // Per sector and type: the three foreign rows are one FIPI line. The day's rate is 277.78 PKR to the dollar
        // (rupee nets 200,000 + 50,000 + 10,000 + 200,000 + 60,000 over US$ 720 + 180 + 36 + 720 + 216).
        var fipi = sectors.Single(r => r.Sector == "Cement" && r.InvestorType == "FIPI");
        Assert.AreEqual(0.000936m, fipi.NetUsdMillions, "the net is the service's own US$");
        Assert.AreEqual(0.003m, fipi.BuyVolumeMillions);
        Assert.AreEqual(Math.Round(360000m / (520000m / 1872m) / 1e6m, 6), fipi.BuyUsdMillions);
        Assert.AreEqual(-0.000216m, sectors.Single(r => r.InvestorType == "MUTUAL FUNDS").NetUsdMillions);
    }

    [TestMethod]
    public void AnEmptyDay_IsNoRows_AndAnUnknownShape_Throws()
    {
        var (sectors, investors) = InvestorFlowFill.Parse("""{"foreign":{"status":"ok","data":[]},"local":{"status":"ok","data":null}}""");
        Assert.AreEqual(0, sectors.Count + investors.Count);
        Assert.ThrowsExactly<InvalidDataException>(() => InvestorFlowFill.Parse("""{"foreign":{"status":"error","message":"invalid_type"},"local":{"data":[]}}"""));
        Assert.ThrowsExactly<InvalidDataException>(() => InvestorFlowFill.Parse(
            """{"foreign":{"data":[{"client":"X","market":"REG","sector":"Cement","buy_vol":1,"buy_val":1,"sell_vol":0,"sell_val":0,"net_val":1,"usd":0}]},"local":{"data":[]}}"""),
            "no US$ to take a rate from");
    }

    [TestMethod]
    public void AFillRepeatingAnEarlierDay_IsFound_AndAQuietDayProvesNothing()
    {
        IReadOnlyList<InvestorTypeFlow> Fill(decimal a, decimal b) =>
            [new(InvestorSide.Foreign, "FOREIGN CORPORATES", "REG", 0, 0, 0, 0, a), new(InvestorSide.Local, "INDIVIDUALS", "REG", 0, 0, 0, 0, b)];
        var earlier = new[] { (Tuesday, (IReadOnlyDictionary<string, decimal>)new Dictionary<string, decimal> { ["FOREIGN CORPORATES"] = 30500m, ["INDIVIDUALS"] = -30500m }) };

        Assert.AreEqual(Tuesday, InvestorFlowFill.RepeatsEarlier(Fill(30507m, -30496m), earlier), "within a few rupees: the same figures");
        Assert.IsNull(InvestorFlowFill.RepeatsEarlier(Fill(91000m, -91000m), earlier));
        Assert.IsNull(InvestorFlowFill.RepeatsEarlier(Fill(30500m, 0m), earlier), "one type that moved is too little to call a copy");
    }

    // ── the client ───────────────────────────────────────────────────────────

    [TestMethod]
    public async Task AWithheldDay_IsServedFromTheResearchService_NamedAndInEveryTotal_AndAskedOnce()
    {
        var store = new InMemoryInvestorFlowStore();
        var fill = new FakeFill(d => d == Copy ? Research() : null);
        var client = Client(new Clock(FridayEvening), fill, store);

        var period = await client.GetPeriodAsync(Tuesday, new DateOnly(2026, 12, 4));

        CollectionAssert.AreEqual(new[] { Tuesday, new DateOnly(2026, 12, 2), Copy, new DateOnly(2026, 12, 4) },
            period.Days.Select(d => d.Date).ToArray(), "3 Dec is a day of figures again");
        Assert.AreEqual(0, period.Quarantined.Count, "a filled day is no gap");
        var filled = period.Days.Single(d => d.Date == Copy);
        Assert.AreEqual("the research service (test)", filled.FilledFrom);
        Assert.AreEqual(InvestorFlowDayState.Valid, filled.State);
        Assert.IsTrue(period.Days.Where(d => d.Date != Copy).All(d => d.FilledFrom is null));
        Assert.AreEqual(200000m, period.InvestorTotals.Single(r => r.InvestorType == "FOREIGN CORPORATES" && r.Market == "REG").NetPkr
            - new[] { 1, 2, 4 }.Sum(d => 30000m + K($"12/{d:00}/2026")), "the fill's rupees are in the period's total");

        // Kept: a second read asks nothing more, the store holds it, and its own tables (the evidence of the repeat) are untouched.
        await client.GetDayAsync(Copy);
        Assert.AreEqual(1, fill.Asked.Count(d => d == Copy));
        var stored = (await store.GetInvestorFlowDaysAsync(Copy, Copy))[Copy];
        Assert.IsNotNull(stored.Fill);
        Assert.AreEqual(InvestorFlowDayState.Quarantined, stored.Verdict!.State, "the verdict on the main source stands");
        Assert.AreEqual(3, stored.Tables.Count);
    }

    [TestMethod]
    public async Task AFillThatRepeatsTheSameDay_FillsNothing_AndIsNotAskedAgainForSixHours()
    {
        // The research service serving 1 Dec's rupee nets for 3 Dec, as SCS did: two types, both matching within a few rupees.
        var k = K("12/01/2026");
        var same = Raw([Row("FOREIGN CORPORATES", true, "Cement", "REG", 30000 + k, 0, 108)],
            [Row("INDIVIDUALS", false, "Cement", "REG", 0, 30000 + k, -108)]);
        var clock = new Clock(FridayEvening);
        var fill = new FakeFill(d => d == Copy ? same : null);
        var client = Client(clock, fill);

        var day = await client.GetDayAsync(Copy);
        Assert.AreEqual(InvestorFlowDayState.Quarantined, day.State);
        Assert.IsNull(day.FilledFrom);

        await client.GetDayAsync(Copy);
        Assert.AreEqual(1, fill.Asked.Count(d => d == Copy), "not asked again inside six hours");
        clock.Now = clock.Now.Add(InvestorFlowClient.FillRetry);
        await client.GetDayAsync(Copy);
        Assert.AreEqual(2, fill.Asked.Count(d => d == Copy), "asked again after");
    }

    [TestMethod]
    public async Task NoFillSource_OrOneWithNothing_LeavesTheGap()
    {
        var none = await Client(new Clock(FridayEvening), null).GetDayAsync(Copy);
        Assert.AreEqual(InvestorFlowDayState.Quarantined, none.State);

        var silent = await Client(new Clock(FridayEvening), new FakeFill(_ => null)).GetDayAsync(Copy);
        Assert.AreEqual(InvestorFlowDayState.Quarantined, silent.State);
        Assert.IsFalse(silent.Published);

        var empty = await Client(new Clock(FridayEvening), new FakeFill(_ => """{"foreign":{"data":[]},"local":{"data":[]}}""")).GetDayAsync(Copy);
        Assert.IsFalse(empty.Published, "an empty answer is not a day of zero flow");
    }

    [TestMethod]
    public async Task AValidDay_IsNeverAskedOfTheFillSource()
    {
        var fill = new FakeFill(_ => Research());
        await Client(new Clock(FridayEvening), fill).GetDayAsync(new DateOnly(2026, 12, 4));
        Assert.AreEqual(0, fill.Asked.Count);
    }
}
