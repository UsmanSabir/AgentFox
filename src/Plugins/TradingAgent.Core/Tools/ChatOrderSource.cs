namespace TradingAgent.Tools;

/// <summary>
/// The execution source of one chat order-tool call (<c>place_order</c>, <c>place_orders</c>).
///
/// <para>
/// <b>Why not the message text alone.</b> The idempotency key no longer hashes <c>TradingSignal.Timestamp</c> (plan
/// step 2, 2026-11-28), so a key now repeats whenever its source and order repeat. A chat message is not an
/// instruction id: a signal channel posts "BUY OGDC 100" again the next day, and with the text as the source that
/// second order was answered with a replay of the first one's result and never reached the broker. The tools' own
/// duplicate filter (<c>DuplicateWindowMinutes</c>) is what decides whether the same words close together are a
/// duplicate; past it, every call is a new instruction, as it was before step 2. The text is kept in the source, after
/// a per-call id, so the ledger still shows what was asked.
/// </para>
///
/// <para>The same string must go to <c>ApprovalIntent.Create</c> and to <c>ExecuteGroupsAsync</c>: the intent's hash
/// covers the source.</para>
/// </summary>
public static class ChatOrderSource
{
    public static string For(string? rawMessage) =>
        $"chat:{Guid.NewGuid():N}:{rawMessage?.Trim() ?? string.Empty}";
}
