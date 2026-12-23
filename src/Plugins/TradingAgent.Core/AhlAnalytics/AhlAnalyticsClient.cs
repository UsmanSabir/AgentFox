using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentFox.Plugins;
using Microsoft.Extensions.Logging;
using TradingAgent.Config;
using TradingAgent.Feed;

namespace TradingAgent.AhlAnalytics;

/// <summary>
/// Hop ① of the AHL Analytics SSO handshake: mints the pre-signed URL that authenticates the caller
/// into the research portal. <see cref="AhlAnalyticsClient"/> depends on this rather than on any one
/// broker integration directly, so which session mints the link is a composition choice rather than a
/// hardcoded one — the community edition wires the AHK browser-cookie session
/// (<see cref="AhkPortalAnalyticsSsoUrlProvider"/>); premium wires its own SOAP session instead
/// (<c>AhlCapitalAnalyticsSsoUrlProvider</c>), so this hop never has to open a browser under
/// <c>BrokerId: ahl</c>. Hops ②/③ below are anonymous HTTP against the token this mints, and never
/// change regardless of which provider is active.
/// </summary>
public interface IAnalyticsSsoUrlProvider
{
    Task<(string? Url, string? Error)> GetAnalyticsSsoUrlAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether a passive caller (a dashboard poll, a watchlist-preset read) may let this hop proceed
    /// RIGHT NOW without the caller opting in explicitly — true when establishing the underlying
    /// session is itself an ordinary authenticated call, false when it can cost a full broker LOGIN the
    /// caller must consent to. The AHK browser-cookie provider mirrors
    /// <see cref="AhkPortalClient.HasSession"/> so a passive poller can never itself launch Chromium;
    /// the AHL SOAP provider is always true, since establishing that session is the same class of call
    /// as every other AHL SOAP read this repo already runs passively.
    /// </summary>
    bool CanHandshakeSafely { get; }
}

/// <summary>
/// Default provider: the AHK browser-cookie session's own <c>GetAnalyticsURL</c> endpoint. This is the
/// ONLY thing that can make this hop cost a login — see <see cref="AhkPortalClient.GetAnalyticsUrlAsync"/>.
/// </summary>
public sealed class AhkPortalAnalyticsSsoUrlProvider : IAnalyticsSsoUrlProvider
{
    private readonly AhkPortalClient _portal;

    public AhkPortalAnalyticsSsoUrlProvider(AhkPortalClient portal) => _portal = portal;

    public Task<(string? Url, string? Error)> GetAnalyticsSsoUrlAsync(CancellationToken ct = default) =>
        _portal.GetAnalyticsUrlAsync(ct);

    public bool CanHandshakeSafely => _portal.HasSession;
}

/// <summary>
/// Talks to the AHL Analytics research portal (<c>data.arifhabibltd.com</c>) over plain HTTP.
/// See <c>docs/ahl-analytics-api.md</c> for the captured protocol.
///
/// <para>
/// <b>The handshake, and why it needs no browser.</b> Three hops: the broker portal mints a
/// pre-signed SSO URL (<c>AhkPortalClient.GetAnalyticsUrlAsync</c>), GETting that URL returns
/// server-rendered HTML whose <c>&lt;meta name="access-token"&gt;</c> carries a Bearer JWT, and every
/// <c>/api/**</c> call then presents that JWT. The token is in a meta tag rather than set by script,
/// so a regex over the response body replaces a headless browser entirely. Only hop ① needs the
/// broker session; hops ② and ③ are anonymous HTTP against a token.
/// </para>
///
/// <para>
/// <b>The token is long-lived, which changes the caching strategy.</b> It is a Laravel Passport
/// personal access token with an <c>exp</c> roughly a year out, and the SSO blob that mints it is
/// replayable — refetching returns the SAME token. So this is not a session to be kept warm; it is a
/// credential to be cached and reused. Re-handshaking per call would burn a broker login for nothing.
/// </para>
///
/// <para>
/// <b>The 401 trap.</b> The portal punishes a burst with <c>401 {"message":"Unauthenticated."}</c>,
/// not 429, while the token remains perfectly valid. A client that treated 401 as "token dead" would
/// re-run the handshake on every throttle, and because hop ① can launch Chromium to restore a dead
/// broker session, that means a LOGIN per throttle against a broker that has withdrawn access before.
/// So: a client-side rate limiter keeps us off the cliff, and a 401 backs off and RETRIES on the same
/// token first, only re-handshaking if the retry also fails.
/// </para>
///
/// <para>
/// Everything is fail-soft — null or empty rather than throwing. Callers are agent tools and a
/// dashboard; both must report a problem rather than propagate one.
/// </para>
/// </summary>
public sealed class AhlAnalyticsClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>
    /// Pulls the Bearer token out of the SSO landing page. Anchored on the meta tag the portal
    /// renders server-side; only the first 8 KB of the document is worth scanning since it lives in
    /// <c>&lt;head&gt;</c>.
    /// </summary>
    private static readonly Regex AccessTokenMeta = new(
        """<meta\s+name=["']access-token["']\s+content=["']([^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The CSRF token from the same landing page, sent on non-GET requests.
    ///
    /// <para>
    /// <b>It is not actually required.</b> Verified live on 2026-08-20: the market-snapshot POST
    /// answers 200 with or without the header. An earlier version of this comment claimed a POST
    /// without it was rejected with 419, and that was wrong — the CSRF theory was a guess made while
    /// the broker's SSO endpoint was down and no live POST could be tried.
    /// </para>
    ///
    /// <para>
    /// What the same test DID establish is the real dependency: the portal's <c>laravel_session</c>
    /// cookie is required for every <c>/api/v3</c> call, GET and POST alike. Bearer alone answers
    /// <c>401 Unauthenticated</c> — see the cookie container in the constructor. The header is still
    /// sent because it is free, harmless, and matches what the portal's own page does.
    /// </para>
    /// </summary>
    private static readonly Regex CsrfTokenMeta = new(
        """<meta\s+name=["']csrf-token["']\s+content=["']([^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IAnalyticsSsoUrlProvider _ssoProvider;
    private readonly IRuntimePluginOptions<AhlAnalyticsConfig> _config;
    private readonly ILogger<AhlAnalyticsClient> _logger;

    /// <summary>Serialises the handshake so a burst of cold callers performs one, not five.</summary>
    private readonly SemaphoreSlim _authGate = new(1, 1);
    /// <summary>Serialises snapshot fetches so a burst does not pull 1.1 MB per caller.</summary>
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);

    private readonly HttpClient _http;

    private string? _bearer;
    private string? _csrf;
    private DateTimeOffset _bearerObtainedAt;

    /// <summary>
    /// The host the SSO landing page was actually served from, which is where every API call must go.
    /// Null until a handshake succeeds, and then <see cref="AhlAnalyticsConfig.BaseUrl"/> is only a
    /// fallback. See <see cref="ApiBaseFrom"/> for why.
    /// </summary>
    private Uri? _landingBase;

    /// <summary>
    /// Why the last call failed, in the caller's words rather than the log's. Surfaced through the
    /// management API and the tools so a failure reports its actual status code instead of a guess:
    /// "the portal could not be reached" is indistinguishable between no session, a throttle, and a
    /// rejected POST, and those need different responses.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Failures already reported today, keyed by method + path + status. Cleared on the date change,
    /// which is also what bounds it: the keys are bounded by the symbol universe within one day and
    /// the whole set is dropped at the roll, so it cannot accumulate (§0.1).
    /// </summary>
    private readonly HashSet<string> _reportedFailures = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _reportedFailuresFor;

    /// <summary>True the first time this exact failure is seen on this date, false every time after.</summary>
    private bool FirstFailureToday(string key)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        lock (_reportedFailures)
        {
            if (_reportedFailuresFor != today)
            {
                _reportedFailures.Clear();
                _reportedFailuresFor = today;
            }
            return _reportedFailures.Add(key);
        }
    }

    private AhlSnapshotData? _snapshot;
    private DateTimeOffset _snapshotAt;

    /// <summary>
    /// When the last handshake attempt failed, and the reason.
    ///
    /// <para>
    /// This is a circuit breaker, and it exists because of a specific incident shape. Hop ① runs
    /// against the broker session, so restoring a dead one launches a browser and LOGS IN. On
    /// 2026-08-20 the broker's <c>GetAnalyticsURL</c> endpoint began answering 500 while everything
    /// else was healthy — a fault no retry can fix. Without a cooldown, every caller that wants a
    /// snapshot re-attempts the handshake, and each attempt can cost a login; a dashboard polling on a
    /// timer then becomes a login generator against an account the broker has already blocked once for
    /// exactly that (see docs/phase-b-runbook.md). Failing fast for a few minutes is strictly better
    /// than rediscovering a permanent outage every thirty seconds.
    /// </para>
    /// </summary>
    private DateTimeOffset _handshakeFailedAt;
    private string? _handshakeError;

    /// <summary>How long to stop attempting the handshake after a failure.</summary>
    private static readonly TimeSpan HandshakeCooldown = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether the handshake is currently in cooldown after a failure, and therefore whether a caller
    /// asking for fresh data will be refused without any network traffic.
    /// </summary>
    public bool HandshakeInCooldown =>
        _handshakeError is not null &&
        DateTimeOffset.UtcNow - _handshakeFailedAt < HandshakeCooldown;

    /// <summary>Timestamps of recent requests, for the client-side rate limiter.</summary>
    private readonly Queue<DateTimeOffset> _recent = new();
    private readonly object _rateLock = new();

    /// <summary>
    /// Daily history is immutable for the duration of a trading session. Cache it per symbol so a
    /// 31-symbol monitor does not spend 31 of the portal's 40 request slots every two minutes and
    /// starve the market-snapshot POST. Per-symbol gates also collapse concurrent cold reads.
    /// Empty/failing responses are never cached, so recovery is immediate.
    /// </summary>
    private readonly AhlDailyCandleCache _dailyCandleCache = new();

    public AhlAnalyticsClient(
        IAnalyticsSsoUrlProvider ssoProvider,
        IRuntimePluginOptions<AhlAnalyticsConfig> config,
        ILogger<AhlAnalyticsClient> logger)
    {
        _ssoProvider = ssoProvider;
        _config = config;
        _logger = logger;

        _http = new HttpClient(new SocketsHttpHandler
        {
            // EXPLICIT cookie jar. The portal requires its laravel_session cookie on every /api/v3
            // call — Bearer alone answers 401 Unauthenticated (verified 2026-08-20, GET and POST
            // alike) — and that cookie is set by the SSO landing page during the handshake. Relying
            // on UseCookies defaulting to true would leave the entire integration resting on a
            // handler default, and the failure if it ever changed would present as "the token stopped
            // working" rather than "cookies were dropped".
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            // Same corporate-proxy reason as AhkPortalClient: without this, every call on a network
            // with an authenticating proxy dies at the tunnel with 407 before reaching the portal,
            // and the symptom is misleading — the handshake's broker hop succeeds (it uses a
            // different client), so it looks like the analytics portal is down rather than the proxy
            // saying no. Null credentials are harmless where no proxy exists.
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            // The SSO hop is an http→https 307 that MUST be followed, and the API hops answer 401
            // rather than redirecting, so unlike the broker portal there is no expiry-detection
            // reason to see redirects.
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        _http.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        _http.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
        _http.DefaultRequestHeaders.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
            "Chrome/151.0.0.0 Safari/537.36");
    }

    private AhlAnalyticsConfig Config => _config.Current;

    /// <summary>Whether the plugin is configured to use the analytics portal at all.</summary>
    public bool Enabled => Config.Enabled;

    /// <summary>Whether a usable Bearer token is already held, WITHOUT performing a handshake.</summary>
    public bool HasToken =>
        _bearer is not null &&
        DateTimeOffset.UtcNow - _bearerObtainedAt < TimeSpan.FromHours(Math.Max(1, Config.TokenLifetimeHours));

    private Uri BaseUri => _landingBase ?? new(Config.BaseUrl.TrimEnd('/') + "/");

    /// <summary>
    /// The API base for a session whose SSO landing page ended at <paramref name="landing"/>: that
    /// page's scheme and host, or <paramref name="configured"/> when the landing is unknown.
    ///
    /// <para>
    /// <b>The API has to be called on the host that set the cookie.</b> Every <c>/api/v3</c> call needs
    /// the <c>laravel_session</c> cookie as well as the Bearer token, and that cookie is scoped to
    /// whichever host served the landing page. On 2026-09-24 AHL moved its dashboard to its vendor's
    /// host, <c>ahl.capitalstake.com</c>, while <see cref="AhlAnalyticsConfig.BaseUrl"/> still named
    /// <c>data.arifhabibltd.com</c>. Measured 2026-09-25 with one token: <b>200</b> on the landing
    /// host and <b>401 Unauthenticated</b> on the configured one, because no cookie was ever set
    /// there. Every call failed for a whole session. The 401s were logged as rate limiting, which
    /// this portal also answers with 401.
    /// </para>
    /// </summary>
    public static Uri ApiBaseFrom(Uri? landing, string configured) =>
        landing is { IsAbsoluteUri: true } && (landing.Scheme == Uri.UriSchemeHttps || landing.Scheme == Uri.UriSchemeHttp)
            ? new Uri(landing.GetLeftPart(UriPartial.Authority) + "/")
            : new Uri(configured.TrimEnd('/') + "/");

    // ── authentication ────────────────────────────────────────────────────────

    /// <summary>
    /// Ensures a Bearer token is held, performing the SSO handshake if not.
    /// </summary>
    /// <param name="force">Discard any held token first — used by the 401 path.</param>
    private async Task<string?> EnsureTokenAsync(bool force, CancellationToken ct)
    {
        if (!Enabled) return null;
        if (!force && HasToken) return _bearer;

        // Fail fast while a previous failure is still cooling down, WITHOUT touching the network — see
        // the field's remarks for why this is a safety property and not an optimisation.
        if (HandshakeInCooldown)
        {
            LastError = _handshakeError;
            return null;
        }

        await _authGate.WaitAsync(ct);
        try
        {
            // Another caller may have completed the handshake while we waited on the gate.
            if (!force && HasToken) return _bearer;
            if (HandshakeInCooldown) { LastError = _handshakeError; return null; }

            // Hop ①: mint the SSO URL. This is the only hop needing a live broker session, and the
            // only one that can cost a login — see IAnalyticsSsoUrlProvider for which session that is.
            var (ssoUrl, hopOneError) = await _ssoProvider.GetAnalyticsSsoUrlAsync(ct);
            if (ssoUrl is null)
            {
                RecordHandshakeFailure(hopOneError ?? "Could not obtain the analytics SSO URL.");
                return null;
            }

            // Hop ②: follow it. The response is HTML; the token is a meta tag in <head>.
            string html;
            Uri? landedOn;
            try
            {
                using var response = await _http.GetAsync(ssoUrl, ct);
                if (!response.IsSuccessStatusCode)
                {
                    RecordHandshakeFailure(
                        $"The analytics SSO landing page answered {(int)response.StatusCode}.");
                    return null;
                }
                html = await response.Content.ReadAsStringAsync(ct);
                // After redirects: the page that set the session cookie, not the URL we asked for.
                landedOn = response.RequestMessage?.RequestUri;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                RecordHandshakeFailure($"The analytics SSO landing page request failed: {ex.Message}");
                return null;
            }

            var match = AccessTokenMeta.Match(html.Length > 16_384 ? html[..16_384] : html);
            if (!match.Success)
            {
                RecordHandshakeFailure(
                    $"The analytics SSO page carried no access-token meta tag ({html.Length} bytes); " +
                    "the portal's markup may have changed.");
                return null;
            }

            _bearer = match.Groups[1].Value;
            _csrf = CsrfTokenMeta.Match(html.Length > 16_384 ? html[..16_384] : html) is { Success: true } c
                ? c.Groups[1].Value
                : null;
            if (_csrf is null)
            {
                _logger.LogWarning("[AhlAnalytics] No csrf-token meta tag on the SSO page; " +
                                   "POST endpoints (market snapshot, news) will likely be refused.");
            }
            _bearerObtainedAt = DateTimeOffset.UtcNow;
            var apiBase = ApiBaseFrom(landedOn, Config.BaseUrl);
            if (!string.Equals(apiBase.Host, new Uri(Config.BaseUrl).Host, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "[AhlAnalytics] The analytics sign-in landed on {Landed}, not the configured {Configured}; " +
                    "API calls will go to {Landed} because that is where the session cookie was set.",
                    apiBase.Host, new Uri(Config.BaseUrl).Host, apiBase.Host);
            }
            _landingBase = apiBase;
            _handshakeError = null;
            LastError = null;
            _logger.LogInformation("[AhlAnalytics] Obtained an analytics API token via SSO.");
            return _bearer;
        }
        finally
        {
            _authGate.Release();
        }
    }

    /// <summary>Opens the cooldown and records the reason for callers to report.</summary>
    private void RecordHandshakeFailure(string reason)
    {
        _handshakeFailedAt = DateTimeOffset.UtcNow;
        _handshakeError = reason;
        LastError = reason;
        _logger.LogWarning(
            "[AhlAnalytics] Handshake failed, not retrying for {Minutes} minutes: {Reason}",
            HandshakeCooldown.TotalMinutes, reason);
    }

    // ── transport ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Blocks until sending one more request keeps us under the configured per-minute ceiling.
    /// Cheap and approximate on purpose — the point is to stay off the portal's 401 cliff, not to
    /// meter precisely.
    /// </summary>
    private async Task ThrottleAsync(CancellationToken ct)
    {
        var limit = Math.Max(1, Config.MaxRequestsPerMinute);

        while (true)
        {
            TimeSpan wait;
            lock (_rateLock)
            {
                var now = DateTimeOffset.UtcNow;
                while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(1))
                    _recent.Dequeue();

                if (_recent.Count < limit)
                {
                    _recent.Enqueue(now);
                    return;
                }

                wait = TimeSpan.FromMinutes(1) - (now - _recent.Peek()) + TimeSpan.FromMilliseconds(50);
            }

            _logger.LogDebug("[AhlAnalytics] Rate limiter holding for {Ms}ms.", (int)wait.TotalMilliseconds);
            await Task.Delay(wait, ct);
        }
    }

    /// <summary>
    /// Sends one API request, handling the throttle-as-401 behaviour described on the class.
    /// </summary>
    /// <param name="contentFactory">
    /// Builds the request body, called once PER ATTEMPT. It has to be a factory rather than an
    /// instance: an <see cref="HttpContent"/> cannot be sent twice, and disposing the request disposes
    /// its content, so a retry that reused one would throw instead of retrying. That turned every
    /// retryable POST failure into a permanent one.
    /// </param>
    private async Task<string?> SendAsync(
        HttpMethod method, string path, Func<HttpContent>? contentFactory, CancellationToken ct)
    {
        if (!Enabled) return null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = await EnsureTokenAsync(force: attempt == 2, ct);
            if (token is null) return null;

            await ThrottleAsync(ct);

            using var request = new HttpRequestMessage(method, new Uri(BaseUri, path.TrimStart('/')));
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

            // CSRF on anything that is not a GET. Not required — the POST succeeds without it — but
            // free to send, and it matches what the portal's own page does, so a future deployment
            // that starts enforcing it will not break us.
            if (method != HttpMethod.Get && _csrf is not null)
            {
                request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", _csrf);
                request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", _csrf);
            }

            if (contentFactory is not null) request.Content = contentFactory();

            try
            {
                using var response = await _http.SendAsync(request, ct);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // Ambiguous by design on this portal: a real auth failure and a rate-limit
                    // rejection are the same status. Back off and retry on the SAME token first; only
                    // the last attempt re-handshakes, so a throttle cannot cost a broker login.
                    var backoff = TimeSpan.FromSeconds(2 * (attempt + 1));
                    _logger.LogWarning(
                        "[AhlAnalytics] {Path} answered 401 (attempt {Attempt}); backing off {Sec}s. " +
                        "On this portal a 401 usually means rate-limited, not unauthenticated.",
                        path, attempt + 1, backoff.TotalSeconds);
                    await Task.Delay(backoff, ct);
                    continue;
                }

                // 419 Page Expired is Laravel's CSRF rejection. The token itself is fine; the CSRF
                // value is stale or was never captured, and both are cured by re-running the
                // handshake — so unlike a 401 this SHOULD re-handshake rather than back off.
                if ((int)response.StatusCode == 419)
                {
                    LastError = "The portal rejected the request as CSRF-expired (419). " +
                                "Re-running the SSO handshake to obtain a fresh CSRF token.";
                    _logger.LogWarning("[AhlAnalytics] {Path} answered 419 (CSRF); re-handshaking.", path);
                    if (attempt < 2) { await EnsureTokenAsync(force: true, ct); continue; }
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    // A real permission boundary — e.g. /analyst-opinion/target, which this account
                    // is not entitled to. Retrying cannot help, so do not.
                    LastError = $"{path} is not permitted for this account (403).";
                    _logger.LogInformation(
                        "[AhlAnalytics] {Path} is not permitted for this account (403).", path);
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    // Include a body snippet: the portal explains itself in the body far more often
                    // than the status code alone does, and without this a failure is only ever
                    // reportable as "could not be reached".
                    var body = await SafeSnippetAsync(response, ct);
                    LastError = $"{method} {path} returned {(int)response.StatusCode}" +
                                (body is null ? "." : $": {body}");

                    // Loud the FIRST time this exact failure is seen today, quiet afterwards. Some
                    // failures here are permanent and expected rather than faults: the portal answers
                    // 500 for a symbol whose history it does not carry, and a recently listed stock an
                    // operator genuinely holds has none — CONFIRMED 2026-09-11, one such ticker
                    // produced twelve identical Warnings in two and a half hours and would have
                    // produced one per pass for as long as it was held.
                    //
                    // It is the repetition that is dropped, never the fact. LastError is untouched, a
                    // DIFFERENT status or path still speaks up at once, and the suppressed ones are
                    // still at Debug. This is the same once-per-day rule ProtectiveStopWorker applies
                    // to a repeating stop refusal, and for the reason given there: the loudest line in
                    // the log repeating itself is how the rest of it stops being read.
                    if (FirstFailureToday($"{method} {path} {(int)response.StatusCode}"))
                        _logger.LogWarning("[AhlAnalytics] {Method} {Path} returned {Status}. {Body}",
                            method, path, (int)response.StatusCode, body);
                    else
                        _logger.LogDebug(
                            "[AhlAnalytics] {Method} {Path} returned {Status} again. {Body}",
                            method, path, (int)response.StatusCode, body);
                    return null;
                }

                LastError = null;
                return await response.Content.ReadAsStringAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                LastError = $"{method} {path} failed: {ex.Message}";
                _logger.LogWarning(ex, "[AhlAnalytics] {Method} {Path} failed.", method, path);
                return null;
            }
        }

        LastError ??= $"{path} still failing after retries.";
        _logger.LogWarning("[AhlAnalytics] {Path} still failing after retries.", path);
        return null;
    }

    /// <summary>A short, log-safe excerpt of a response body; null when it cannot be read.</summary>
    private static async Task<string?> SafeSnippetAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body)) return null;
            body = body.Replace('\n', ' ').Replace('\r', ' ').Trim();
            return body.Length > 200 ? body[..200] + "\u2026" : body;
        }
        catch
        {
            return null;
        }
    }

    private async Task<T?> GetJsonAsync<T>(string path, CancellationToken ct) where T : class
    {
        var body = await SendAsync(HttpMethod.Get, path, null, ct);
        return Deserialize<T>(body, path);
    }

    private async Task<T?> PostJsonAsync<T>(
        string path, Func<HttpContent>? contentFactory, CancellationToken ct) where T : class
    {
        var body = await SendAsync(HttpMethod.Post, path, contentFactory, ct);
        return Deserialize<T>(body, path);
    }

    private T? Deserialize<T>(string? body, string endpoint) where T : class
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(body, Json);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("[AhlAnalytics] {Endpoint} returned unparseable JSON: {Message}",
                endpoint, ex.Message);
            return null;
        }
    }

    // ── whole-market snapshot ─────────────────────────────────────────────────

    /// <summary>
    /// The whole-market snapshot, cached for <see cref="AhlAnalyticsConfig.SnapshotCacheSeconds"/>.
    ///
    /// <para>
    /// This one call is what makes the movers screens and a market-wide scan cheap: 857 equities with
    /// prices, technicals, float, circuit caps and fundamentals, for one request. Everything derived
    /// from it — gainers, unusual volume, sector rotation — is a sort over this object, not more I/O.
    /// </para>
    /// </summary>
    /// <param name="allowHandshake">
    /// Whether this caller may perform the SSO handshake. Passive callers may pass true only after
    /// <see cref="AhkPortalClient.HasSession"/> proves the broker session is already live; in that
    /// case hop ① is a cheap authenticated GET and cannot launch a browser login. Cold passive
    /// callers still pass false. Agent- and user-initiated calls may pass true unconditionally.
    /// </param>
    public async Task<AhlSnapshotData?> GetMarketSnapshotAsync(
        bool forceRefresh = false, bool allowHandshake = true, CancellationToken ct = default)
    {
        if (!Enabled) return null;

        var ttl = TimeSpan.FromSeconds(Math.Max(5, Config.SnapshotCacheSeconds));
        if (!forceRefresh && _snapshot is not null && DateTimeOffset.UtcNow - _snapshotAt < ttl)
            return _snapshot;

        // A polled caller may only ever serve what a token already reachable can produce. Without a
        // token it returns the cached snapshot if one exists, and otherwise nothing at all — never a
        // handshake.
        if (!allowHandshake && !HasToken)
        {
            LastError ??= _handshakeError
                ?? "Waiting for an existing broker session before establishing the separate AHL " +
                   "analytics session. This view will never launch a broker login.";
            return _snapshot;
        }

        await _snapshotGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _snapshot is not null && DateTimeOffset.UtcNow - _snapshotAt < ttl)
                return _snapshot;

            // The endpoint is a POST with a form body; `item=market` is the only value the portal's
            // own UI ever sends. Built per attempt — see SendAsync's contentFactory.
            var response = await PostJsonAsync<AhlMarketSnapshot>(
                "api/v3/market?path=/req",
                () => new FormUrlEncodedContent(
                    new Dictionary<string, string> { ["item"] = "market" }),
                ct);

            if (response?.Data?.Equities is null or { Count: 0 })
            {
                LastError ??= "The market snapshot returned no equities.";
                _logger.LogWarning("[AhlAnalytics] Market snapshot came back without equities.");
                return _snapshot; // keep serving the previous one rather than dropping to nothing
            }

            _snapshot = response.Data;
            _snapshotAt = DateTimeOffset.UtcNow;
            _logger.LogDebug("[AhlAnalytics] Snapshot refreshed: {Equities} equities, state {State}.",
                _snapshot.Equities!.Count, _snapshot.MarketState);
            return _snapshot;
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    // ── candles ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Daily candles — about 1235 bars (five years) in one call, <b>oldest first</b> after the
    /// reversal this method performs.
    ///
    /// <para>
    /// <b>These closes are corporate-action adjusted</b> and the portal ignores any parameter asking
    /// otherwise, so they will NOT reconcile against a broker fill price for any symbol that has had
    /// a bonus or split. Use them for structure — levels, trends, indicators — and never to
    /// reconstruct what a trade actually cost. Fractional-paisa closes are the adjustment fingerprint.
    /// </para>
    /// </summary>
    public Task<IReadOnlyList<AhlCandle>> GetDailyCandlesAsync(
        string symbol, CancellationToken ct = default) => GetDailyCandlesAsync(symbol, 0, ct);

    /// <summary>
    /// Daily candles with a requested depth. Cached shorter responses become eligible for a retry
    /// after 15 minutes (or the configured TTL, if shorter), not the default 12 hours.
    /// The depth is not a promise that pre-listing history exists. A cached series ending before
    /// <paramref name="expectedThrough"/> (the last completed session) is retried on the same short bound,
    /// because the portal publishes a session's bar the next morning.
    /// </summary>
    public async Task<IReadOnlyList<AhlCandle>> GetDailyCandlesAsync(
        string symbol, int minimumCandles, CancellationToken ct = default, DateOnly? expectedThrough = null)
    {
        var normalized = symbol.Trim().ToUpperInvariant();
        var ttl = TimeSpan.FromMinutes(Math.Max(1, Config.DailyCandleCacheMinutes));
        return await _dailyCandleCache.GetAsync(normalized, ttl, async token =>
        {
            // Snapshot requests own this gate from before the SSO handshake until the market POST
            // completes. Candle reads never create that handshake themselves, so once a cold
            // snapshot publishes the token they pause here instead of racing 30+ GETs into the
            // shared rate limiter ahead of the POST that makes the dashboard usable.
            await _snapshotGate.WaitAsync(token);
            _snapshotGate.Release();

            var response = await GetJsonAsync<AhlCandleResponse>(
                $"api/v3/market?path=/daily/{Uri.EscapeDataString(normalized)}", token);
            return Reverse(response?.Data);
        }, ct, minimumCandles, expectedThrough);
    }

    /// <summary>
    /// One-minute intraday candles, <b>oldest first</b> after reversal.
    /// </summary>
    /// <param name="range">
    /// Only <c>1D</c>, <c>2D</c> and <c>5D</c> exist — every other window (<c>1M</c>, <c>1Y</c>, …)
    /// answers 500. Longer history is the daily endpoint's job.
    /// </param>
    public async Task<IReadOnlyList<AhlCandle>> GetIntradayCandlesAsync(
        string symbol, string range = "1D", CancellationToken ct = default)
    {
        var normalised = range.ToUpperInvariant();
        if (normalised is not ("1D" or "2D" or "5D"))
        {
            _logger.LogWarning(
                "[AhlAnalytics] Intraday range '{Range}' is not supported by the portal " +
                "(only 1D, 2D, 5D); using 1D.", range);
            normalised = "1D";
        }

        var response = await GetJsonAsync<AhlCandleResponse>(
            $"api/v3/market?path=/intraday/{Uri.EscapeDataString(symbol)}/{normalised}", ct);
        return Reverse(response?.Data);
    }

    /// <summary>
    /// Flips the portal's newest-first ordering to the oldest-first every consumer expects. Done once
    /// here rather than at each call site, because a series read backwards produces indicators that
    /// look plausible and are wrong.
    /// </summary>
    private static IReadOnlyList<AhlCandle> Reverse(List<AhlCandle>? data)
    {
        if (data is null or { Count: 0 }) return [];
        var copy = new List<AhlCandle>(data);
        copy.Reverse();
        return copy;
    }

    // ── company statements ────────────────────────────────────────────────────

    /// <summary>
    /// A company statement matrix. <paramref name="type"/> is one of <c>fundamentals</c>,
    /// <c>income</c>, <c>balance</c>, <c>other</c>, <c>shareholders</c>;
    /// <paramref name="interval"/> is <c>annual</c> or <c>quarterly</c>.
    /// Only <c>type=fundamentals</c> carries <c>sector_stats</c>.
    /// </summary>
    public Task<AhlStatementResponse?> GetStatementAsync(
        string symbol, string type, string interval = "annual", CancellationToken ct = default) =>
        GetJsonAsync<AhlStatementResponse>(
            $"api/v3/company-statement?symbol={Uri.EscapeDataString(symbol)}" +
            $"&interval={Uri.EscapeDataString(interval)}&type={Uri.EscapeDataString(type)}", ct);

    /// <summary>Company profile — sector, description, fiscal year end, par value, employees.</summary>
    public Task<AhlProfileResponse?> GetProfileAsync(string symbol, CancellationToken ct = default) =>
        GetJsonAsync<AhlProfileResponse>(
            $"api/v3/company-statement?symbol={Uri.EscapeDataString(symbol)}" +
            "&interval=annual&type=profile", ct);

    // ── events ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Full payout and result history for a symbol — dividends, bonuses, rights, ex-dates and book
    /// closure windows, plus the parsed result figures. Hundreds of rows going back years.
    /// </summary>
    public async Task<IReadOnlyList<AhlAnnouncement>> GetPayoutHistoryAsync(
        string symbol, CancellationToken ct = default) =>
        await GetJsonAsync<List<AhlAnnouncement>>(
            $"api/v3/payouts/announcement-break-down/{Uri.EscapeDataString(symbol)}", ct) ?? [];

    /// <summary>Announcements for a symbol over a date window.</summary>
    public async Task<IReadOnlyList<AhlAnnouncement>> GetAnnouncementsAsync(
        string symbol, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        await GetJsonAsync<List<AhlAnnouncement>>(
            $"announcements/{Uri.EscapeDataString(symbol)}" +
            $"?rangeFrom={from:yyyy-MM-dd}&rangeTo={to:yyyy-MM-dd}&type=ALL", ct) ?? [];

    /// <summary>
    /// Market-wide UPCOMING board meetings. The pre-trade event-risk signal: a meeting scheduled for
    /// tomorrow is knowable today, and PSX day orders plus non-surviving protective stops mean an
    /// unplanned hold through one is real exposure.
    /// </summary>
    public async Task<IReadOnlyList<AhlAnnouncement>> GetBoardMeetingsAsync(
        CancellationToken ct = default) =>
        await GetJsonAsync<List<AhlAnnouncement>>("api/v1/announcements/board-meeting", ct) ?? [];

    /// <summary>Market-wide financial results as they post.</summary>
    public async Task<IReadOnlyList<AhlAnnouncement>> GetFinancialResultsAsync(
        CancellationToken ct = default) =>
        await GetJsonAsync<List<AhlAnnouncement>>("api/v1/announcements/financial-result", ct) ?? [];

    // ── insiders, news, research ───────────────────────────────────────────────

    /// <summary>
    /// Insider transactions, market-wide or for one symbol. Note the two dates on each row: key
    /// signals off <c>notice_date</c> (disclosure), not <c>date</c> (dealing) — they differ by days
    /// and only the former is when the market could have known.
    /// </summary>
    public async Task<IReadOnlyList<AhlInsiderTransaction>> GetInsiderTransactionsAsync(
        string? symbol = null, CancellationToken ct = default)
    {
        var path = "insider-transaction/api?sort=desc";
        if (!string.IsNullOrWhiteSpace(symbol)) path += "&symbol=" + Uri.EscapeDataString(symbol);
        return await GetJsonAsync<List<AhlInsiderTransaction>>(path, ct) ?? [];
    }

    /// <summary>News for a symbol, or market-wide with <c>GENERIC</c>.</summary>
    public async Task<IReadOnlyList<AhlNewsItem>> GetNewsAsync(
        string symbol = "GENERIC", CancellationToken ct = default)
    {
        var response = await PostJsonAsync<AhlNewsResponse>(
            $"api/v3/news/{Uri.EscapeDataString(symbol)}", null, ct);
        return response?.Data ?? [];
    }

    /// <summary>
    /// AHL's own analyst notes for a symbol — full body text, not just a PDF link. This is the
    /// broker's house view on instruments this account can actually trade.
    /// </summary>
    public async Task<IReadOnlyList<AhlResearchNote>> GetResearchNotesAsync(
        string symbol, int count = 10, CancellationToken ct = default) =>
        await GetJsonAsync<List<AhlResearchNote>>(
            $"client-research-v2/data/list?count={count}&offset=0" +
            $"&symbol={Uri.EscapeDataString(symbol)}", ct) ?? [];

    /// <summary>
    /// Precomputed indicators for the whole market.
    ///
    /// <para>
    /// <b>These disagree with indicators computed from the same vendor's candles</b> — MACFL on
    /// 2026-08-19 returned CCI −34.27 here against 215.23 computed locally, and RSI 78.22 against
    /// 76.84. The portal's own UI does not use this endpoint; it computes from candles. So this is a
    /// cross-check, not a source of truth, and <see cref="AhlAnalyticsConfig.PreferPortalIndicators"/>
    /// defaults to false for that reason.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<AhlSymbolIndicators>> GetIndicatorsAsync(
        CancellationToken ct = default)
    {
        var response = await GetJsonAsync<AhlIndicatorsResponse>("api/v3/indicators", ct);
        return response?.Data ?? [];
    }

    /// <summary>Macro indicators — GDP and similar, as reported by the portal's economy panel.</summary>
    public async Task<string?> GetEconomyDataRawAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, "api/v3/economy-data", null, ct);

    /// <summary>
    /// NCCPL's FIPI/LIPI rows for one day, <paramref name="type"/> <c>foreign</c> or <c>local</c>: one row per investor type ×
    /// sector × market, in PKR and shares, with the net in US$ (docs/investor-flows.md, "Alternate source"). It must be a POST:
    /// a GET answers "No data found". Raw, because the investor-flow store keeps a filled day as served; null when the portal
    /// does not answer.
    /// </summary>
    public async Task<string?> GetPortfolioInvestmentsRawAsync(string type, DateOnly day, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Post,
            $"api/v3/portfolio-investments?type={Uri.EscapeDataString(type)}&date={day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}",
            null, ct);

    public void Dispose()
    {
        _http.Dispose();
        _authGate.Dispose();
        _snapshotGate.Dispose();
    }
}
