using System.Collections.Concurrent;
using AgentFox.Plugins.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingAgent.Broker;
using TradingAgent.Config;
using TradingAgent.Market;
using TradingAgent.Persistence;
using TradingAgent.Reconciliation;
using TradingAgent.Research;

namespace TradingAgent.Watchlist;

/// <summary>A stop proposed for a holding nothing (or not enough) protects. Never placed until a person confirms it.</summary>
public sealed record ProposedStop(string Symbol, string Mode, decimal Trigger, decimal Limit, int Quantity, string Reason, DateTime ProposedUtc);

/// <summary>The whole answer behind the dashboard's coverage chips and banner.</summary>
public sealed record CoverageReport(
    bool Supported,
    bool Healthy,
    DateTime? ReadUtc,
    bool NativeStops,
    IReadOnlyList<HoldingCoverage> Holdings,
    IReadOnlyDictionary<string, ProposedStop> Proposals,
    string? Reason = null,
    IReadOnlyDictionary<string, decimal>? Prices = null,
    IReadOnlyDictionary<string, decimal>? BuyPrices = null,
    string? StopAction = null,
    bool? MarketOrdersAllowed = null);

/// <summary>
/// The P0 coverage watch (owner, 2026-11-28): every two minutes, the protection status of every holding. A holding that
/// becomes Unprotected or only partly covered — typically a buy that just filled — gets ONE alert (per symbol, status
/// and quantity, per day) with a PROPOSED stop: the plan's own initial stop when it sets one under the price, else TRADE,
/// 2 × ATR below the entry; INVESTMENT, 15% below the highest weekly close. Nothing is placed: the owner protects it from the holding row, which calls
/// <c>POST /api/trading/protective-stops</c>.
///
/// <para>With auto-protect OFF ("Protect: None") the suggestion is still worked out for the Protection page, but nothing is
/// sent (owner, 2026-12-27): the owner chose to hold without stops, and was then told about every holding every day.</para>
/// </summary>
public sealed class ProtectionCoverageWatch(IServiceProvider services, ILogger<ProtectionCoverageWatch> logger) : BackgroundService
{
    internal const string Rule = "coverage";
    /// <summary>The decision-log rule for what auto-protect set or resized.</summary>
    internal const string AutoRule = "auto-protect";
    private readonly ConcurrentDictionary<string, ProposedStop> _proposals = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _alerted = [];
    /// <summary>The PKT day whose already-reported holdings were read back from the decision log (once a day, and after a restart).</summary>
    private DateOnly? _restoredFor;

    public IReadOnlyDictionary<string, ProposedStop> Proposals => _proposals;

    // Suggestions the owner declined, per symbol, for the PKT day they were declined (owner, 2026-12-01: a "no" on the phone
    // holds for that day). Memory only, at most one per held symbol; a new day or a restart forgets them.
    private readonly ConcurrentDictionary<string, DateOnly> _declined = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The owner declined the suggested stop for <paramref name="symbol"/>: it is withdrawn and not suggested again until the
    /// next PKT day. True when a suggestion was there to withdraw.
    /// </summary>
    public bool Decline(string symbol)
    {
        _declined[symbol] = PsxTime.Today();
        return _proposals.TryRemove(symbol, out _);
    }

    /// <summary>"Protect: All" overrides the day's declines: the owner has now asked for every holding to be protected.</summary>
    public void ForgetDeclines() => _declined.Clear();

    /// <summary>
    /// A position plan was saved or deleted: the stop suggested for <paramref name="symbol"/> may now be different (its initial stop, its
    /// mode, its opening date), so it is worked out again, in one pass, awaited up to <paramref name="wait"/>. A suggestion is
    /// otherwise kept until the holding is covered, so a saved plan changed nothing on the page (owner, 2026-12-23). The pass
    /// also lets auto-protect set the first stop at once, from the plan. It is never cancelled once started. True when the
    /// pass finished inside the wait.
    /// </summary>
    public async Task<bool> PlanChangedAsync(string symbol, TimeSpan wait)
    {
        _proposals.TryRemove(symbol.Trim(), out _);
        var finished = await TradingCoreEndpoints.AwaitPassAsync(() => RunPassAsync(CancellationToken.None), wait);
        if (!finished)
            logger.LogInformation("[Coverage] {Symbol}: the pass after a plan change did not finish in {Wait}; the next pass works the stop out.",
                symbol, wait);
        return finished;
    }

    private bool DeclinedToday(string symbol, DateOnly today) =>
        _declined.TryGetValue(symbol, out var day) && day == today;

    // The broker's average buy rates, read at most once per BuyRatesLife however often the page polls the report.
    private static readonly TimeSpan BuyRatesLife = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim _buyRatesGate = new(1, 1);
    private (IReadOnlyDictionary<string, decimal> Rates, DateTime AtUtc)? _buyRates;

    /// <summary>The average buy rate per held symbol (broker account read), cached for ten minutes.</summary>
    internal async Task<IReadOnlyDictionary<string, decimal>> CachedBuyRatesAsync(CancellationToken ct)
    {
        if (_buyRates is { } fresh && DateTime.UtcNow - fresh.AtUtc < BuyRatesLife) return fresh.Rates;
        await _buyRatesGate.WaitAsync(ct);
        try
        {
            if (_buyRates is { } again && DateTime.UtcNow - again.AtUtc < BuyRatesLife) return again.Rates;
            var rates = await BuyRatesAsync(services, logger, ct);
            _buyRates = (rates, DateTime.UtcNow);
            return rates;
        }
        finally { _buyRatesGate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(90), stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunPassAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "[Coverage] Pass failed; trying again shortly."); }
            try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Every holding's coverage now, from the last account read and the stop and armed-order books.</summary>
    public static async Task<CoverageReport> ReadAsync(IServiceProvider services, CancellationToken ct)
    {
        var native = services.GetService<IBrokerAdapter>() is not IBrokerNativeStopSupport s || s.NativeStopsSupported;
        var proposals = services.GetService<ProtectionCoverageWatch>()?.Proposals
                        ?? new Dictionary<string, ProposedStop>(StringComparer.OrdinalIgnoreCase);
        var snapshot = services.GetRequiredService<TradingReconciliationState>().Current;
        if (!snapshot.Supported)
            return new CoverageReport(false, false, null, native, [], proposals, "This broker connection does not report holdings.");

        var today = DateOnly.FromDateTime(services.GetRequiredService<IMarketCalendar>().GetStatus().PktNow);
        using var scope = services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();
        var stops = (await repository.GetProtectiveStopsAsync(openOnly: true, ct)).Where(x => x.State == "active").ToList();
        var armed = (await repository.GetArmedOrdersAsync(armedOnly: true, ct))
            .Where(o => o.Action.Equals("SELL", StringComparison.OrdinalIgnoreCase)).ToList();

        var worker = services.GetService<TradingAgent.Trading.ProtectiveStopWorker>();
        var holds = worker?.ExternalHolds ?? new Dictionary<string, ExternalCancelHold>(StringComparer.Ordinal);

        // Where each stop's order is NOW (owner, 2026-11-30): only what rests at the broker is shown as protected.
        // Without the stop worker (a host that does not run it) nothing is known, so nothing is claimed.
        var action = ProtectiveStopActionSetting.Of(services.GetService<ProtectiveStopActionSetting>());
        var stranded = worker?.Stranded;
        var now = DateTime.UtcNow;
        var placements = stops.ToDictionary(x => x.StopId, x => ProtectionCoverage.PlacementOf(x, today, now,
            watchedHere: action != ProtectiveStopAction.Place, heldOff: holds.ContainsKey(x.StopId),
            stranded: stranded is not null && stranded.TryGetValue(x.StopId, out var st) ? st : null), StringComparer.Ordinal);

        var holdings = snapshot.Positions.Where(p => p.Quantity > 0)
            .Select(p => ProtectionCoverage.Classify(p.Symbol.ToUpperInvariant(), (int)Math.Floor(p.Quantity),
                stops.Where(x => x.Symbol.Equals(p.Symbol, StringComparison.OrdinalIgnoreCase)).ToList(),
                armed.Where(o => o.Symbol.Equals(p.Symbol, StringComparison.OrdinalIgnoreCase)).ToList(), native, today,
                worker is null ? null : placements))
            .Select(h => WithHolds(h, holds))
            .OrderBy(h => h.Symbol, StringComparer.Ordinal)
            .ToList();
        return new CoverageReport(true, snapshot.Healthy, snapshot.CheckedUtc, native, holdings, proposals,
            snapshot.Healthy ? null : snapshot.Reason, await PricesAsync(services, holdings.Select(h => h.Symbol), ct),
            await HeldBuyPricesAsync(services, holdings.Select(h => h.Symbol), ct),
            action.ToString(), worker?.MarketOrdersAllowed);
    }

    /// <summary>Each holding's average buy rate, from the watch's ten-minute cache; none without the watch.</summary>
    private static async Task<IReadOnlyDictionary<string, decimal>> HeldBuyPricesAsync(IServiceProvider services,
        IEnumerable<string> symbols, CancellationToken ct)
    {
        if (services.GetService<ProtectionCoverageWatch>() is not { } watch) return new Dictionary<string, decimal>();
        var all = await watch.CachedBuyRatesAsync(ct);
        return symbols.Where(all.ContainsKey).ToDictionary(s => s, s => all[s], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The last price of each holding, so the page can show how far each stop sits below it. Best effort and quick: the
    /// merged quote snapshot (broker feed, then the PSX market watch, which still prices every stock after the close);
    /// a symbol without a positive price is left out rather than shown as zero, and a failed or slow read leaves all out.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, decimal>> PricesAsync(IServiceProvider services,
        IEnumerable<string> symbols, CancellationToken ct)
    {
        var prices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (services.GetService<CompositeLiveQuoteSource>() is not { } source) return prices;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var quotes = (await source.GetQuotesAsync(timeout.Token)).Quotes;
            foreach (var symbol in symbols)
                if (quotes.TryGetValue(symbol, out var q) && q.Current is > 0m and var price) prices[symbol] = price;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services.GetService<ILogger<ProtectionCoverageWatch>>()?.LogDebug(ex, "[Coverage] Prices for the coverage report were not read.");
        }
        return prices;
    }

    /// <summary>
    /// Marks every stop kept off the book (ExternalCancels) and says so in the holding's warnings: an active stop that is
    /// not at the broker must not read as protection.
    /// </summary>
    internal static HoldingCoverage WithHolds(HoldingCoverage h, IReadOnlyDictionary<string, ExternalCancelHold> holds)
    {
        if (!h.Stops.Any(s => holds.ContainsKey(s.StopId))) return h;
        var warnings = h.Warnings.ToList();
        var stops = h.Stops.Select(s =>
        {
            if (!holds.TryGetValue(s.StopId, out var hold)) return s;
            warnings.Add(hold.Kind == ExternalCancelHold.OffToday
                ? $"The stop at {s.Trigger:0.##} is kept off today at your request: nothing protects these shares until the next session."
                : $"The stop at {s.Trigger:0.##} was cancelled outside Stockji; it comes back at about {PsxTime.Now(hold.UntilUtc):HH:mm} PKT.");
            return s with { HoldKind = hold.Kind, HeldUntilUtc = hold.Kind == ExternalCancelHold.Wait ? hold.UntilUtc : null };
        }).ToList();
        return h with { Stops = stops, Warnings = warnings };
    }

    /// <summary>
    /// The broker's average buy rate per held symbol, for the fallback stop (owner, 2026-11-29). Empty when the account
    /// cannot be read: the fallback then uses the percent below the close.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, decimal>> BuyRatesAsync(IServiceProvider services, ILogger logger,
        CancellationToken ct)
    {
        var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (services.GetService<IBrokerAccountReader>() is not { } reader) return rates;
        try
        {
            var account = await reader.ReadAccountAsync(ct);
            if (account.HoldingsAvailable)
                foreach (var h in account.Holdings)
                    if (h.Symbol is { Length: > 0 } s && h.AverageCost is > 0) rates[s.Trim()] = h.AverageCost.Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "[Coverage] Average buy rates could not be read; the fallback uses the close.");
        }
        return rates;
    }

    /// <summary>
    /// What was already reported today, read back from the decision log (each row carries its report key as the subject),
    /// so a restart neither writes the same rows again nor re-sends the alerts. Once per PKT day; a failed read is tried
    /// again on the next pass rather than treated as "nothing reported".
    /// </summary>
    private async Task RestoreAlertedAsync(ITradingRepository repository, DateOnly today, CancellationToken ct)
    {
        if (_restoredFor == today || repository is not IRuleShadowLog log) return;
        try
        {
            var since = TimeZoneInfo.ConvertTimeToUtc(today.ToDateTime(TimeOnly.MinValue), PsxTime.Zone);
            foreach (var row in await log.GetRuleShadowDecisionsAsync(since, Rule, ct))
                if (row.SubjectId is { Length: > 0 } key && key.StartsWith($"{today:yyyyMMdd}:", StringComparison.Ordinal))
                    _alerted.Add(key);
            _restoredFor = today;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[Coverage] Today's reported holdings could not be read back; trying again next pass.");
        }
    }

    /// <summary>The stop the watch suggests for the shares of <paramref name="h"/> nothing covers; null without settled prices.</summary>
    private async Task<ProposedStop?> ProposeAsync(HoldingCoverage h, PositionPlan plan, TradingAgentOptions options, DateOnly today,
        CancellationToken ct)
    {
        var reading = await PositionModeWorker.ReadSettledAsync(services, h.Symbol, logger, ct);
        if (reading.Closes.Count == 0) return null;
        var last = reading.Closes[^1].Close;
        var weekly = PositionModes.WeeklyCloses(reading.Closes, today);
        var buyRates = await CachedBuyRatesAsync(ct);
        decimal? buy = buyRates.TryGetValue(h.Symbol, out var rate) ? rate : null;
        var level = PositionModes.InvestmentCatastrophicLevel(weekly, plan.OpenedOn,
            options.InvestmentMode.CatastrophicBelowHighestWeeklyClosePct, PositionModes.PeakCap(buy, last));
        return PositionModes.AdviseStop(plan, currentTrigger: null, last, reading.Atr, null, level, options, buy) is { } a
            ? new ProposedStop(h.Symbol, PositionModes.Effective(plan), a.Level,
                PositionPlans.LimitFor(a.Level, plan, options.StopLimitOffsetPct), h.Held - h.CoveredQuantity, a.Reason, DateTime.UtcNow)
            : null;
    }

    /// <summary>Whether a suggestion was worked out today for the shares nothing covers now.</summary>
    internal static bool IsCurrent(ProposedStop proposal, HoldingCoverage h, DateOnly today) =>
        proposal.Quantity == h.Held - h.CoveredQuantity
        && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(proposal.ProposedUtc, PsxTime.Zone)) == today;

    // Auto-protect refusals already logged today (day:symbol:reason), memory only, today's only: swept each pass.
    private readonly HashSet<string> _autoRefused = [];

    // One pass at a time: the loop and "Protect: All" both run passes, and two at once could each set the same stop.
    private readonly SemaphoreSlim _passGate = new(1, 1);

    /// <summary>What one pass did: the symbols newly alerted, and what auto-protect set or resized (one line each).</summary>
    public sealed record PassResult(IReadOnlyList<string> Alerted, IReadOnlyList<string> AutoProtected);

    /// <summary>One pass. Internal for tests: returns the symbols newly alerted.</summary>
    internal async Task<IReadOnlyList<string>> RunOnceAsync(CancellationToken ct) => (await RunPassAsync(ct)).Alerted;

    /// <summary>One pass, now: auto-protect first (when on), then the alerts for whatever still needs a stop.</summary>
    public async Task<PassResult> RunPassAsync(CancellationToken ct)
    {
        await _passGate.WaitAsync(ct);
        try { return await RunPassCoreAsync(ct); }
        finally { _passGate.Release(); }
    }

    private async Task<PassResult> RunPassCoreAsync(CancellationToken ct)
    {
        // The alerts and proposed stops are part of the protection features (off by default); the report itself
        // still answers GET /api/trading/protection/coverage.
        if (!ProtectionFeatures.IsOn(services.GetService<ProtectionFeatures>())) return new([], []);
        var report = await ReadAsync(services, ct);
        if (!report.Supported || !report.Healthy) return new([], []);
        var options = services.GetRequiredService<IOptions<TradingAgentOptions>>().Value;
        var today = DateOnly.FromDateTime(services.GetRequiredService<IMarketCalendar>().GetStatus().PktNow);

        foreach (var gone in _proposals.Keys.Where(k => !report.Holdings.Any(h => h.Symbol == k && ProtectionCoverage.NeedsStop(h))).ToList())
            _proposals.TryRemove(gone, out _);
        foreach (var (symbol, day) in _declined.ToArray())
            if (day != today) _declined.TryRemove(symbol, out _);

        using var scope = services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITradingRepository>();
        await RestoreAlertedAsync(repository, today, ct);
        var plans = repository is IPositionPlanStore planStore
            ? (await planStore.GetPositionPlansAsync(ct)).ToDictionary(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, PositionPlan>(StringComparer.OrdinalIgnoreCase);
        PositionPlan PlanOf(string symbol) => plans.GetValueOrDefault(symbol) ?? new PositionPlan { Symbol = symbol };

        var autoProtect = StopAutoProtect.IsOn(services);
        var (handled, autoLines) = autoProtect
            ? await AutoProtectAsync(scope.ServiceProvider, repository, report, PlanOf, options, today, ct)
            : (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<string>());

        var alerted = new List<string>();
        foreach (var h in report.Holdings.Where(ProtectionCoverage.NeedsStop))
        {
            if (handled.Contains(h.Symbol)) continue;
            if (!autoProtect)
            {
                // Protect: None. The page keeps a current suggestion; no alert, phone request or decision-log row. The
                // holding is not marked as reported, so switching auto-protect back on the same day can still tell it.
                if (DeclinedToday(h.Symbol, today)) continue;
                if (_proposals.TryGetValue(h.Symbol, out var shown) && IsCurrent(shown, h, today)) continue;
                if (await ProposeAsync(h, PlanOf(h.Symbol), options, today, ct) is { } suggested) _proposals[h.Symbol] = suggested;
                else _proposals.TryRemove(h.Symbol, out _);
                continue;
            }
            var key = $"{today:yyyyMMdd}:{h.Symbol}:{h.Status}:{h.Held}:{h.CoveredQuantity}";
            // Reported once a day per state; the proposal is worked out whenever it is missing, so a holding whose stop
            // was removed again the same day gets its proposal back without a second alert (owner, 2026-11-29).
            var alertDue = !_alerted.Contains(key);
            if (!alertDue && _proposals.ContainsKey(h.Symbol)) continue;
            if (DeclinedToday(h.Symbol, today)) continue;

            var proposal = await ProposeAsync(h, PlanOf(h.Symbol), options, today, ct);
            if (proposal is not null) _proposals[h.Symbol] = proposal;
            if (!alertDue) continue;
            _alerted.Add(key);
            alerted.Add(h.Symbol);
            if (proposal is not null)
                ProtectionRequests.Tell(services, new ProtectionRequest(ProtectionRequest.StopPlace, h.Symbol, proposal.Quantity,
                    proposal.Trigger, proposal.ProposedUtc, ProtectionRequests.StopPlaceDeadline(DateTime.UtcNow), null, Rule,
                    proposal.Reason), logger);

            var what = h.CoveredQuantity == 0
                ? (h.Status == CoverageStatus.TakeProfitOnly ? "only take-profit sells are armed; nothing acts on a fall" : "nothing protects it")
                : $"only {h.CoveredQuantity:N0} of {h.Held:N0} shares are covered";
            if (repository is IRuleShadowLog log)
            {
                try
                {
                    await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(DateTime.UtcNow, Rule, h.Symbol, key, h.Status,
                        proposal is null ? "No stop suggested: no price history could be read" : $"Stop at {proposal.Trigger:0.##} on {proposal.Quantity:N0} shares: {proposal.Reason}", what), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "[Coverage] Decision-log row not written."); }
            }
            logger.LogWarning("[Coverage] {Symbol}: {What}.", h.Symbol, what);
            if (services.GetService<IUserNotifier>() is { } notifier)
            {
                try
                {
                    await notifier.NotifyAsync($"⚠️ **{(h.CoveredQuantity == 0 ? "Unprotected" : "Partly protected")} — {h.Symbol}**\n• {h.Held:N0} shares held: {what}.\n"
                        + (proposal is null ? "• No stop level could be worked out (no settled prices): set one by hand.\n"
                            : $"• Proposed ({proposal.Mode}): a stop at {proposal.Trigger:0.##} for {proposal.Quantity:N0} shares — {proposal.Reason}.\n")
                        + "_Nothing was placed. Protect it from the holding row, or set your own stop._", TradingTopics.ExitRule);
                }
                catch (Exception ex) { logger.LogWarning(ex, "[Coverage] Could not deliver the alert."); }
            }
        }
        return new(alerted, autoLines);
    }

    /// <summary>
    /// Auto-protect (owner, 2026-12-02): a holding with no stop gets the one this watch suggests, and a stop a person set is
    /// kept sized to the holding (<see cref="StopAutoProtect"/>). Returns the symbols it acted on or is waiting on, which get
    /// no "unprotected" alert this pass, and one line per stop set or resized, told together in one message. A holding whose
    /// level cannot be worked out (no settled prices) or whose stop is refused falls through to the ordinary alert.
    /// </summary>
    private async Task<(HashSet<string> Handled, List<string> Lines)> AutoProtectAsync(IServiceProvider scoped,
        ITradingRepository repository, CoverageReport report, Func<string, PositionPlan> planOf, TradingAgentOptions options,
        DateOnly today, CancellationToken ct)
    {
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();
        _autoRefused.RemoveWhere(k => !k.StartsWith($"{today:yyyyMMdd}:", StringComparison.Ordinal));
        var open = await repository.GetProtectiveStopsAsync(openOnly: true, ct);
        foreach (var h in report.Holdings)
        {
            if (DeclinedToday(h.Symbol, today)) continue;
            var plan = planOf(h.Symbol);
            if (StopAutoProtect.Decide(h, open, plan) is not { } step) continue;

            if (step.Kind == StopAutoProtect.Wait)
            {
                handled.Add(h.Symbol);
                continue;
            }

            if (step is { Kind: StopAutoProtect.Resize, Head: { } head })
            {
                handled.Add(h.Symbol);
                var resized = StopAutoProtect.Resized(head, step.Quantity, h.Held);
                var line = $"{h.Symbol}: the stop at {head.StopTrigger:0.##} now covers {step.Quantity:N0} shares (was {head.DesiredQuantity:N0}; {h.Held:N0} held)";

                // Bought below the stop (owner, 2026-12-03): growing it as it is would ask to sell the whole holding at once,
                // so the first stop is worked again from the lowest buy, over every share. The one automatic LOWER there is.
                decimal? price = report.Prices?.TryGetValue(h.Symbol, out var p) == true ? p : null;
                if (StopAutoProtect.BoughtBelowStop(head, step.Quantity, price))
                {
                    var reading = await PositionModeWorker.ReadSettledAsync(services, h.Symbol, logger, ct);
                    var rates = await CachedBuyRatesAsync(ct);
                    if (StopAutoProtect.FromLowestBuy(PositionModes.Effective(plan), rates.TryGetValue(h.Symbol, out var r) ? r : null,
                            price!.Value, reading.Atr, options) is not { } redo)
                    {
                        if (_autoRefused.Add($"{today:yyyyMMdd}:{h.Symbol}:below-stop"))
                            logger.LogWarning("[Coverage] {Symbol}: bought below the stop at {Stop}, and no lower level could be worked out; the stop was not grown.",
                                h.Symbol, head.StopTrigger);
                        continue;
                    }
                    resized = resized with
                    {
                        StopTrigger = redo.Level,
                        StopLimit = PositionPlans.LimitFor(redo.Level, plan, options.StopLimitOffsetPct),
                        LoweringAuthorizedBy = "auto-protect: shares bought below the stop (owner rule, 2026-12-03)",
                        StateReason = $"Shares bought below the stop at {head.StopTrigger:0.##}: worked again at {redo.Level:0.##} ({redo.Reason}) "
                                      + $"on {step.Quantity:N0} share(s)."
                    };
                    line = $"{h.Symbol}: bought below the stop at {head.StopTrigger:0.##}, so it is now {redo.Level:0.##} on {step.Quantity:N0} shares ({redo.Reason})";
                }

                try
                {
                    await repository.SaveProtectiveStopAsync(resized, ct);
                }
                catch (Exception ex) when (ex is ProtectiveStopSupersedeConflictException or ProtectiveStopLoweringRefusedException)
                {
                    // Another replacement got there first (a raise, a shrink, a person); this one is tried on the next pass.
                    logger.LogWarning("[Coverage] {Symbol}: stop {StopId} not resized to {Quantity}: {Why}", h.Symbol, head.StopId, step.Quantity, ex.Message);
                    continue;
                }
                lines.Add(line);
                await RecordAutoAsync(repository, h.Symbol, $"Stop on {head.DesiredQuantity:N0}", $"Resized to {step.Quantity:N0}", line, ct);
                logger.LogWarning("[Coverage] Auto-protect: {Line}.", line);
                continue;
            }

            var proposal = await ProposeAsync(h, plan, options, today, ct);
            if (proposal is null) continue;
            var outcome = await TradingCoreEndpoints.ProtectHoldingAsync(scoped, new ProtectHoldingRequest(h.Symbol, proposal.Trigger,
                proposal.Limit, step.Quantity, $"Auto-protect: {proposal.Reason}."), "Stockji", "auto-protect", ct);
            if (!outcome.Accepted)
            {
                // Tried again every pass (the price or the account read may change), told once a day per reason.
                if (_autoRefused.Add($"{today:yyyyMMdd}:{h.Symbol}:{outcome.Message}"))
                    logger.LogWarning("[Coverage] Auto-protect could not set a stop on {Symbol}: {Why}", h.Symbol, outcome.Message);
                continue;
            }
            handled.Add(h.Symbol);
            _proposals.TryRemove(h.Symbol, out _);
            var set = $"{h.Symbol}: a stop at {proposal.Trigger:0.##} on {step.Quantity:N0} shares ({proposal.Mode}: {proposal.Reason})";
            lines.Add(set);
            await RecordAutoAsync(repository, h.Symbol, h.Status, $"Stop at {proposal.Trigger:0.##} on {step.Quantity:N0}", set, ct);
            logger.LogWarning("[Coverage] Auto-protect: {Line}.", set);
        }

        if (lines.Count > 0 && services.GetService<IUserNotifier>() is { } notifier)
        {
            var action = ProtectiveStopActionSetting.Of(services.GetService<ProtectiveStopActionSetting>());
            var atStop = action switch
            {
                ProtectiveStopAction.Ask => "At a stop you are asked before anything is sold.",
                ProtectiveStopAction.Alert => "At a stop you are told; nothing is sold.",
                _ => "At a stop the shares are sold at the broker."
            };
            try
            {
                await notifier.NotifyAsync("🛡️ **Protected automatically**\n" + string.Join("\n", lines.Select(l => $"• {l}."))
                    + $"\n_{atStop} To stop this, choose Protect: None on the Protection page._", TradingTopics.ExitRule);
            }
            catch (Exception ex) { logger.LogWarning(ex, "[Coverage] Could not deliver the auto-protect message."); }
        }
        return (handled, lines);
    }

    private async Task RecordAutoAsync(ITradingRepository repository, string symbol, string before, string after, string why,
        CancellationToken ct)
    {
        if (repository is not IRuleShadowLog log) return;
        try
        {
            await log.RecordRuleShadowDecisionAsync(new RuleShadowDecision(DateTime.UtcNow, AutoRule, symbol,
                $"{PsxTime.Today():yyyyMMdd}:{symbol}:{Guid.NewGuid():N}", before, after, why), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "[Coverage] Decision-log row not written."); }
    }
}
