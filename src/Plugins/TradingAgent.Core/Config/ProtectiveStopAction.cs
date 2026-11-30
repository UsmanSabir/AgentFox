using AgentFox.Plugins;
using Microsoft.Extensions.Options;

namespace TradingAgent.Config;

/// <summary>
/// What a protective stop does when its trigger is reached, agent-wide (owner, 2026-11-30).
///
/// <para>
/// <b>Place</b> (the default) rests the stop at the broker: it works while this agent is down, and nothing can ask
/// anybody first, because it fires at the venue. <b>Alert</b> and <b>Ask</b> keep the order off the broker and watch
/// the price here instead, with the stop's local backstop as the watcher: at the trigger, Alert tells the owner and
/// sells nothing; Ask files a sell proposal the owner approves within <see cref="TradingAgentOptions.ProtectiveStopAskMinutes"/>,
/// and a proposal nobody approves lapses with nothing sold. Both work only while the agent runs and sees live prices,
/// and a fast fall or a gap can pass the level before anybody reads the message — which is why Place is the default
/// and these are a choice.
/// </para>
/// </summary>
public enum ProtectiveStopAction
{
    Place,
    Alert,
    Ask
}

/// <summary>
/// The effective <see cref="ProtectiveStopAction"/>: the Settings value first (runtime, per account, no restart), then
/// <see cref="TradingAgentOptions.ProtectiveStopAction"/>. Only with the protection features on
/// (<see cref="ProtectionFeatures"/>); off, every stop is placed at the broker as before.
/// </summary>
public sealed class ProtectiveStopActionSetting(
    IOptions<TradingAgentOptions> options, ProtectionFeatures? features = null, PluginConfigManager? configs = null)
{
    public const string SettingKey = "protectiveStopAction";

    public ProtectiveStopAction Current => Effective(features, configs?.GetConfig("trading-agent"), options.Value);

    /// <summary>Pure, for tests: a readable runtime value wins, an unreadable one falls back to the configured default.</summary>
    public static ProtectiveStopAction Effective(
        ProtectionFeatures? features, IReadOnlyDictionary<string, object?>? runtime, TradingAgentOptions options)
    {
        if (!ProtectionFeatures.IsOn(features)) return ProtectiveStopAction.Place;
        if (runtime is not null && runtime.TryGetValue(SettingKey, out var raw)
            && Enum.TryParse<ProtectiveStopAction>(raw?.ToString()?.Trim(), ignoreCase: true, out var chosen)
            && Enum.IsDefined(chosen))
            return chosen;
        return options.ProtectiveStopAction;
    }

    /// <summary>For workers built without the setting (test hosts): absent means Place, the behaviour before it existed.</summary>
    public static ProtectiveStopAction Of(ProtectiveStopActionSetting? setting) => setting?.Current ?? ProtectiveStopAction.Place;
}
