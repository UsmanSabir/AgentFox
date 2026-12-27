using AgentFox.Plugins;
using Microsoft.Extensions.Options;

namespace TradingAgent.Config;

/// <summary>
/// Exposes the trading settings that the runtime overlay actually consumes, plus the AHK broker
/// connection (portal URL and credentials) as a separate definition. Credential values are declared
/// <c>Sensitive</c>: the web layer masks them on read and the config store encrypts them at rest,
/// and changes are applied by <see cref="TradingAgent.Broker.AhkBroker"/> on the next browser
/// session (see the credential-change listener in the trading entry plugin's module).
/// </summary>
public sealed class TradingPluginConfigDefinitionProvider : IPluginConfigDefinitionProvider
{
    /// <summary>Plugin-config name holding the AHK broker connection overlay.</summary>
    public const string BrokerPluginName = "trading-agent-broker";

    private readonly IOptions<TradingAgentOptions> _options;
    private readonly IOptions<AhkConfig> _ahk;

    public TradingPluginConfigDefinitionProvider(
        IOptions<TradingAgentOptions> options,
        IOptions<AhkConfig> ahk)
    {
        _options = options;
        _ahk = ahk;
    }

    public IEnumerable<PluginConfigDefinition> GetDefinitions()
    {
        var options = _options.Value;
        yield return new PluginConfigDefinition
        {
            PluginName = "trading-agent",
            DisplayName = "PSX Trading Agent",
            Description = "Runtime policy overrides used by the isolated PSX specialist. Credentials, "
                        + "risk limits, approvals, and the kill switch remain in the dedicated Trading page.",
            Fields =
            [
                new PluginConfigFieldDefinition
                {
                    Key = "executionMode",
                    Label = "Execution mode",
                    Description = "Controls whether proposals can progress to deterministic execution.",
                    Type = "select",
                    DefaultValue = options.ExecutionMode,
                    Options = ["Disabled", "Paper", "Shadow", "ApprovalRequired", "BoundedAuto"]
                },
                new PluginConfigFieldDefinition
                {
                    Key = "autoExecute",
                    Label = "Auto execute",
                    Description = "Allows automatic execution only when the selected mode and safety policy permit it.",
                    Type = "boolean",
                    DefaultValue = options.AutoExecute
                },
                new PluginConfigFieldDefinition
                {
                    Key = "minConfidence",
                    Label = "Minimum confidence",
                    Description = "Minimum parsed signal confidence accepted by the runtime policy.",
                    Type = "select",
                    DefaultValue = options.MinConfidence,
                    Options = ["LOW", "MEDIUM", "HIGH"]
                },
                new PluginConfigFieldDefinition
                {
                    Key = "maxBatchValuePkr",
                    Label = "Max batch value (PKR)",
                    Description = "Largest total value of the orders sent together, a single order included. "
                                + "0 means no limit. Takes effect on the next order.",
                    Type = "number",
                    DefaultValue = options.MaxBatchValuePkr
                },
                new PluginConfigFieldDefinition
                {
                    Key = "tradingStop",
                    Label = "Trading stop",
                    Description = "EntriesOff: no new buys; protective stops, take-profits and exits keep working. " +
                                  "FullStop: nothing is sent, protective stops included — PSX clears every resting " +
                                  "order at the close, so positions are unprotected from the next session on. " +
                                  "Takes effect on the next order without a restart.",
                    Type = "select",
                    DefaultValue = options.TradingStop.ToWire(),
                    Options = ["Off", "EntriesOff", "FullStop"]
                },
                new PluginConfigFieldDefinition
                {
                    Key = ProtectionFeatures.SettingKey,
                    Label = "Protection features (preview)",
                    Description = "Shows the protection panels, coverage badges and banner, and turns on their alerts and " +
                                  "proposals: coverage, exit rules, stop advice, pre-event, corporate actions and the " +
                                  "daily loss limit. Off by default while it is evaluated. The order " +
                                  "safety fixes run either way.",
                    Type = "boolean",
                    DefaultValue = options.ProtectionFeaturesEnabled
                },
                new PluginConfigFieldDefinition
                {
                    Key = ProtectiveStopActionSetting.SettingKey,
                    Label = "Protective stops",
                    Description = "What a protective stop does at its trigger. Place: the stop rests at the broker and works " +
                                  "even while the agent is down (the default). Alert: nothing is placed; you are told when " +
                                  "the price reaches the stop and nothing is sold. Ask: nothing is placed; at the stop you " +
                                  "get a sell proposal to approve, and if you do not approve it in time nothing is sold. " +
                                  "Alert and Ask work only while the agent runs, and a fast fall or a gap can pass the level " +
                                  "first. Needs the protection features on. A stop already at the broker stays there until " +
                                  "it is cancelled or the session ends.",
                    Type = "select",
                    DefaultValue = options.ProtectiveStopAction.ToString(),
                    Options = ["Place", "Alert", "Ask"]
                },
                new PluginConfigFieldDefinition
                {
                    Key = "exitRulesAction",
                    Label = "Exit rules",
                    Description = "What a position plan's exit rules do when they fire. Propose: a trade proposal you " +
                                  "approve (the default). Act: the sale is armed (in ApprovalRequired it still asks). Off.",
                    Type = "select",
                    DefaultValue = options.ExitRulesAction.ToString(),
                    Options = ["Off", "Propose", "Act"]
                },
                new PluginConfigFieldDefinition
                {
                    Key = "autoRaiseStops",
                    Label = "Move stops up automatically",
                    Description = "After each close, raise every stop you set to the level its position's mode gives " +
                                  "(Trade: break-even, then 3 × ATR below the highest close; Investment: 3.5 × ATR; a " +
                                  "position plan's own Trail × ATR wins). A stop is never lowered. What happens AT the stop " +
                                  "still follows Protective stops: with Ask, nothing is sold without your approval. Off: the " +
                                  "new level is only suggested. Needs the protection features on.",
                    Type = "boolean",
                    DefaultValue = options.AutoRaiseStops
                },
                new PluginConfigFieldDefinition
                {
                    Key = "autoProtect",
                    Label = "Protect every holding automatically",
                    Description = "Give every holding a stop by itself, at the level that would be suggested, and keep it " +
                                  "sized to the holding: a buy grows the stop, a sale shrinks it, at the same level. A stock " +
                                  "whose plan turns it off, or whose last stop you remove, is left alone. What happens AT the " +
                                  "stop still follows Protective stops. Off: stops are only suggested on the Protection page, with no " +
                                  "notification, and share changes leave them alone. Needs the protection features on.",
                    Type = "boolean",
                    DefaultValue = options.AutoProtect
                },
                new PluginConfigFieldDefinition
                {
                    Key = "dailyLossLimitPct",
                    Label = "Daily loss limit (%)",
                    Description = "When the day's loss reaches this percent of the start-of-day value, new buys switch off " +
                                  "until the next session. Protective stops and sells keep working. 0 turns it off.",
                    Type = "number",
                    DefaultValue = options.DailyLossLimitPct
                },
                new PluginConfigFieldDefinition
                {
                    Key = "dailyLossLimitPkr",
                    Label = "Daily loss limit (PKR)",
                    Description = "The same as an amount; whichever limit is reached first applies. 0 turns it off.",
                    Type = "number",
                    DefaultValue = options.DailyLossLimitPkr
                },
                new PluginConfigFieldDefinition
                {
                    Key = "killSwitch",
                    Label = "Kill switch (FullStop)",
                    Description = "Legacy emergency stop. On is FullStop and overrides Trading stop; to resume, turn " +
                                  "this off AND set Trading stop to Off.",
                    Type = "boolean",
                    DefaultValue = options.KillSwitch
                }
            ]
        };

        var ahk = _ahk.Value;
        yield return new PluginConfigDefinition
        {
            PluginName = BrokerPluginName,
            DisplayName = "AHK Broker Connection",
            Description = "Portal URL and login credentials for the AHK browser broker. " +
                          "Changes take effect on the next broker session; leave a field blank " +
                          "to keep using the value from appsettings.",
            Fields =
            [
                new PluginConfigFieldDefinition
                {
                    Key = "portalUrl",
                    Label = "Portal URL",
                    Description = "AHK trading portal address.",
                    DefaultValue = ahk.PortalUrl
                },
                new PluginConfigFieldDefinition
                {
                    Key = "username",
                    Label = "Username",
                    Description = "AHK portal login user id.",
                    DefaultValue = ahk.Username
                },
                new PluginConfigFieldDefinition
                {
                    Key = "password",
                    Label = "Password",
                    Description = "AHK portal login password. Stored encrypted; shown masked.",
                    Sensitive = true,
                    // Never expose the appsettings secret itself; the mask only signals "configured".
                    DefaultValue = string.IsNullOrEmpty(ahk.Password) ? null : PluginConfigSecrets.Mask
                },
                new PluginConfigFieldDefinition
                {
                    Key = "maxOrderValuePkr",
                    Label = "Max order value (PKR)",
                    Description = "Largest value one order may have (quantity × price). 0 means no limit. "
                                + "Takes effect on the next order.",
                    Type = "number",
                    DefaultValue = ahk.MaxOrderValuePkr
                },
                new PluginConfigFieldDefinition
                {
                    Key = "tradingPin",
                    Label = "Trading PIN",
                    Description = "PIN entered on the order form. Stored encrypted; shown masked.",
                    Sensitive = true,
                    DefaultValue = string.IsNullOrEmpty(ahk.TradingPin) ? null : PluginConfigSecrets.Mask
                }
            ]
        };
    }
}
