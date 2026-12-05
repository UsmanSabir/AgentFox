using AgentFox.Plugins;
using Microsoft.Extensions.Options;

namespace TradingAgent.Config;

/// <summary>
/// The per-account switch for the protection work users SEE (owner, 2026-11-29: evaluate on one hosted account whether
/// real users need it or it is noise). Off by default.
///
/// <para>
/// <b>Off</b> hides the protection UI (banner, coverage chip, Stops and Plan under holdings, the health and
/// decision-log panels, the trading-mode card) and silences every new alert and proposal: coverage alerts, exit rules,
/// stop advice, pre-event trims, corporate-action proposals and the daily loss guard. The portfolio review, its panel
/// and its daily alert are NOT behind it since 2026-12-05 (owner): it is allocation, not protection.
/// <b>Not</b> switched by it, and always on: the order-pipeline safety fixes — the EntriesOff / FullStop split,
/// sells exempt from the order-value cap, protective stops working in ApprovalRequired, up-only stops, and live
/// coverage and halt handling (each behind its own Off / Shadow / On rollout).
/// </para>
///
/// <para>Settings key <see cref="SettingKey"/> first (runtime, per account, no restart), then
/// <see cref="TradingAgentOptions.ProtectionFeaturesEnabled"/>.</para>
/// </summary>
public sealed class ProtectionFeatures(IOptions<TradingAgentOptions> options, PluginConfigManager? configs = null)
{
    public const string SettingKey = "protectionFeatures";

    public bool Enabled => Read(configs?.GetConfig("trading-agent"), options.Value);

    /// <summary>The runtime setting when it is a readable boolean, else the configured default.</summary>
    public static bool Read(IReadOnlyDictionary<string, object?>? runtime, TradingAgentOptions options)
    {
        if (runtime is not null && runtime.TryGetValue(SettingKey, out var raw))
        {
            if (raw is bool b) return b;
            if (bool.TryParse(raw?.ToString(), out var parsed)) return parsed;
        }
        return options.ProtectionFeaturesEnabled;
    }

    /// <summary>For workers built without the switch (test hosts): absent means on, so their tests see the feature.</summary>
    public static bool IsOn(ProtectionFeatures? features) => features?.Enabled ?? true;
}
