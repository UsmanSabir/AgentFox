using System.Collections.Concurrent;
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
/// site fails loudly and is not hammered, and recent days are re-read while settled ones are kept.
/// All figures are invented; the shapes are the site's, captured 2026-12-13.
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
        public Func<string, string, (HttpStatusCode, string)> Answer { get; set; } = (method, date) => (HttpStatusCode.OK, method switch
        {
            InvestorFlowClient.SectorMethod => SectorDay,
            InvestorFlowClient.ForeignMethod => ForeignDay,
            InvestorFlowClient.LocalMethod => LocalDay,
            _ => Nothing
        });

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

    private static InvestorFlowClient Client(FakeSite site, Clock clock, bool enabled = true) => new(
        Options.Create(new TradingAgentOptions { InvestorFlowsEnabled = enabled, InvestorFlowsBaseUrl = "https://flows.test/" }),
        new WeekdayCalendar(),
        NullLogger<InvestorFlowClient>.Instance,
        new HttpClient(site),
        clock);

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
    public async Task ADayIsThreeRequestsForThatOneDate_AndARepeatAsksNothing()
    {
        var site = new FakeSite();
        var client = Client(site, new Clock(FridayEvening));

        var day = await client.GetDayAsync(Thursday);
        await client.GetDayAsync(Thursday);

        Assert.IsTrue(day.Published);
        Assert.AreEqual(3, site.Requests.Count);
        CollectionAssert.AreEquivalent(
            new[] { InvestorFlowClient.SectorMethod, InvestorFlowClient.ForeignMethod, InvestorFlowClient.LocalMethod },
            site.Requests.Select(r => r.Method).ToArray());
        Assert.IsTrue(site.Requests.All(r => r.Body == """{"date1":"12/10/2026","date2":"12/10/2026"}"""), site.Requests.First().Body);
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

        // Mon 7 → Sun 13: five weekdays asked, the weekend not, Sunday past today not either.
        var period = await client.GetPeriodAsync(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 13));

        Assert.AreEqual(5 * 3, site.Requests.Count);
        Assert.AreEqual(4, period.Days.Count);
        CollectionAssert.AreEqual(new[] { Friday }, period.NotPublished.ToArray());
        var cementFipi = period.SectorTotals.Single(r => r.Sector == "Cement" && r.InvestorType == "FIPI");
        Assert.AreEqual(4 * 0.5m, cementFipi.NetUsdMillions);
        Assert.AreEqual(4 * 0.75m, cementFipi.SellUsdMillions);
        var individualsReg = period.InvestorTotals.Single(r => r.InvestorType == "INDIVIDUALS" && r.Market == "REG");
        Assert.AreEqual(4 * -10000m, individualsReg.NetPkr);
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

        Assert.IsNotNull(latest);
        Assert.AreEqual(Thursday, latest.Date);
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
        Assert.AreEqual(6, site.Requests.Count);

        clock.Now += InvestorFlowClient.RecentDayTtl + TimeSpan.FromMinutes(1);
        await client.GetDayAsync(Thursday);
        await client.GetDayAsync(settled);

        Assert.AreEqual(9, site.Requests.Count, "only the recent day is asked again");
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
}
