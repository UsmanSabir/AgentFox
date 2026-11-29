using AgentFox.ChannelTests.Simulation;

namespace AgentFox.ChannelTests;

/// <summary>A proposal executed by a person in ApprovalRequired: the click is the approval that mode asks for.</summary>
[TestClass]
public sealed class ProposalApprovalTests
{
    /// <summary>
    /// A person clicking "execute" on a proposal is an approval. In ApprovalRequired the click now carries the single-use
    /// intent that mode demands; before, every proposal was refused in it.
    /// </summary>
    [TestMethod]
    public async Task InApprovalRequiredAClickedApprovalExecutesTheExactOrdersShown()
    {
        using var h = new ProtectionHarness(0m, "PPL");
        h.Options.ExecutionMode = "ApprovalRequired";
        var groups = new[] { (IReadOnlyList<TradingAgent.Models.TradingSignal>)[new TradingAgent.Models.TradingSignal
            { IsSignal = true, Action = "BUY", Symbol = "PPL", Quantity = 10, OrderType = "LIMIT", EntryPrice = 225m, Confidence = "HIGH" }] };

        var unapproved = await h.Manager.ExecuteGroupsAsync(groups, "proposal:p1",
            TradingAgent.Manager.ExecutionAuthorization.Attendant("owner"));
        var approved = await h.Manager.ExecuteGroupsAsync(groups, "proposal:p1", h.Approvals.AuthorizeAttended(groups, "proposal:p1", "owner"));

        Assert.IsFalse(unapproved.Executed, "Attendant alone is still refused in ApprovalRequired");
        Assert.IsTrue(approved.Executed, approved.Reason);
    }
}
