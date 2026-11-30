using TradingAgent.Observability;

namespace AgentFox.ChannelTests;

/// <summary>The operator-access record shown to the user (owner P0, 2026-11-28).</summary>
[TestClass]
public sealed class OperatorReadsTests
{
    [TestMethod]
    public void RecordsAreReadNewestFirstAndBadLinesAreSkipped()
    {
        var reads = OperatorReads.Parse(
        [
            """{"utc":"2026-11-28T10:00:00Z","operator":"owner","from":"203.0.113.9","tenant":"alice","what":"health","reason":"user asked why a stop is missing"}""",
            "not json",
            """{"utc":"not a date","operator":"x","what":"health","reason":"x"}""",
            """{"utc":"2026-11-29T09:00:00Z","operator":"owner","from":"local","tenant":"alice","what":"coverage","reason":"checking coverage"}""",
            "",
        ]);
        Assert.AreEqual(2, reads.Count);
        Assert.AreEqual(("coverage", "checking coverage"), (reads[0].What, reads[0].Reason));
        Assert.AreEqual(new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc), reads[1].Utc);
        Assert.AreEqual(DateTimeKind.Utc, reads[1].Utc.Kind);
    }

    [TestMethod]
    public void NoFileMeansNoOperatorAccess() =>
        Assert.AreEqual(0, OperatorReads.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "operator-reads.jsonl")).Count);
}
