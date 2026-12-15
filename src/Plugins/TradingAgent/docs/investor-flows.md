# Investor flows (FIPI/LIPI)

Who bought and who sold on PSX each day, by **investor type** and by **sector**. NCCPL publishes these
figures after the close. `InvestorFlowClient` (`TradingAgent.Core/Research`) reads them, and the core route
`GET /trading/investor-flows` serves them. **Nothing trades on these figures.** They are for display and
research only.

## What the data is, and what it is not

- **Investor types:** FIPI (foreign) is Foreign Corporates, Foreign Individual and Overseas Pakistani. LIPI
  (local) is Individuals, Companies, Banks/DFI, Mutual Funds, Insurance Companies, NBFC, Broker Proprietary
  Trading and Other Organization.
- **Never per stock.** NCCPL publishes only these totals. The data can say "mutual funds net sold banks
  on Thursday" but not which bank.
- **End of day only.** NCCPL releases a day's figures the same evening. "Today" stays empty until then.
- **Why only NCCPL can produce it.** Every investor's UIN is registered with NCCPL under an investor type,
  and every trade clears there with both UINs attached. A broker sees only its own clients' trades, so any
  site showing these figures is republishing NCCPL's.
- **The two sides cancel out.** Every share bought was sold by someone, so within a sector the net figures
  of all investor types add up to roughly zero.

## Source

NCCPL's own pages (nccpl.com.pk) sit behind a Cloudflare browser challenge, measured 2026-12-13, which a
server cannot pass, and this client does not try to get past it. SCS Trade republishes the same tables at
`scstrade.com/FIPILIPI.aspx` through ASP.NET page methods, and that is what this client reads. **It is an
unofficial source.** The methods are the site's own plumbing, not a published API, and they can change or
disappear without notice. A changed shape fails loudly (`InvestorFlowUnavailableException`). It never turns
into wrong figures. Every answer carries `source`, naming both NCCPL and SCS.

Each table is one request: `POST {InvestorFlowsBaseUrl}/FIPILIPI.aspx/{method}` with the body
`{"date1":"MM/dd/yyyy","date2":"MM/dd/yyyy"}` and `Content-Type: application/json`. The answer is
`{"d":[…]}`, and a day with nothing is `{"d":[]}`.

| method | rows | units |
| --- | --- | --- |
| `loadfipisector` | sector × investor type (`FLSectorName`, `FLTypeNew`; FIPI as one line) | US$ millions; volume in millions of shares (the site does not label it) |
| `loadfipi` | foreign investor type × PSX market (`FLType`, `FLMarket`) | PKR, shares |
| `loadlipi` | local investor type × PSX market | PKR, shares |

The source publishes sells as negative numbers. The client turns them positive, and net is buy minus
sell. The client strips " (mn$)" from sector names. The site has more methods (`loadmainsum`,
`loadmainsumdetails`, `loadmain`, `loadfipiInvestor`) that the client does not use.

**A range query gives the same totals as adding up its days** (verified 2026-12-13 for Dec 10–11).
That is why the client asks for one day at a time and adds up periods itself.

## Requests and caching

- **One day at a time, three requests for each day.** Every agent behind a shared cache therefore asks
  the same questions.
- **Days not asked at all:** days the market calendar says were not traded, and future days. They are
  answered empty.
- **At most two requests in flight per agent.** A period is at most **31 days**.
- **Cached in memory, one entry per day:** a day within 3 days of today for **30 min** (it may still be
  published or corrected), an older day for **12 h**, a failure for **5 min**. The cache holds at most
  400 days. Expired entries are swept on every new entry, and a restart drops everything.

**Hosted agents** set `Plugins__TradingAgent__InvestorFlowsBaseUrl=http://stockji-psx:8081`, which points
them at the hosting machine's shared cache (premium `deploy/hosted/vm/psx/nginx.conf`). The site then sees
one client however many agents run. On-prem and desktop agents ask scstrade.com directly. One user is a
few requests a day.

## Settings

| option | default | |
| --- | --- | --- |
| `InvestorFlowsEnabled` | `true` | off: the route answers `enabled: false` and nothing is asked |
| `InvestorFlowsBaseUrl` | `https://scstrade.com` | the shared cache's address on a hosting machine |

## The route

`GET /trading/investor-flows`

- **No dates:** the latest published day, looking back up to 10 days. The answer is
  `{ enabled, available, source, today, latest: { date, sectors[], investors[], published } }`.
- **`?from=yyyy-MM-dd&to=yyyy-MM-dd`** (either one alone means that single day): the period's
  `sectorTotals[]` and `investorTotals[]`, plus `publishedDays[]` and `notPublished[]` (trading days with
  nothing yet). Add `daily=true` to also get each day's rows in `days[]`.
- **When the site fails:** `available: false` with `error` and `retryAfterUtc`. A bad date or a range
  over 31 days answers 400.

`GET /trading/investor-flows/sector?symbol=XYZ` answers a stock's PSX sector:
`{ enabled, available, symbol, sectorCode, sectorName }`. It exists for a view that shows how a stock's
sector traded, since NCCPL publishes flows by sector and never by stock. It is read from the shared,
briefly cached PSX market watch, so it adds no upstream read. `available: false` means the market watch
lists no sector for that symbol, or could not be read.

The caller decides which NCCPL sector the stock falls under, by matching names against the sectors in the
reading it shows ("Oil & Gas" and "Oil and Gas" compare equal). NCCPL names about ten sectors and groups
every other sector as "All other Sectors".

## Alternate source: the broker's research service (measured 2026-12-15, not wired)

The broker research dashboard (CapitalStake, the same site behind the chart's daily bars and the Dividends tab) serves
the same NCCPL tables. Measured on AHL (`ahl.capitalstake.com`) on 2026-12-15 at about 12:30 PKT. Nothing reads it
yet. This section is here so a switch can start from measurements, not from a guess.

### The request

`POST https://{house research host}/api/v3/portfolio-investments?type={foreign|local}&…`, with an empty body and
`X-Requested-With: XMLHttpRequest`. It uses the same sign-in as every other `/api/v3` call
([ahl-analytics-api.md](ahl-analytics-api.md), "The authentication chain"): the `Bearer` access token **and** the
`laravel_session` cookie. Either one alone answers `401 Unauthenticated`.

**It must be a POST.** A GET answers `200 {"response":"success","message":"No data found","data":null}`. That is
why ahl-analytics-api.md recorded this endpoint as "not provisioned" in August 2026.

| Query | Answer |
| --- | --- |
| `date=yyyy-MM-dd` | **That day's raw rows** (below). One day only: a `period` beside it is ignored. A day with nothing (Sunday 2026-12-13, and 2026-12-15 before NCCPL's evening release) is `{"status":"ok","message":"","data":[]}` |
| `period=1d` | the latest published day, summed |
| `period=10d` | the last 10 trading days, one entry each, summed |
| `period=3m` | 14 weekly entries, labelled like `"Dec 13 - Dec 19"` |
| `period=1y` | 13 monthly entries, labelled like `"Dec 2026"` |
| `period=` `5d` `7d` `15d` `20d` `30d` `1m` `6m` `ytd` `60d` `90d` | `{"status":"error","message":"invalid_type"}` |
| no `period` and no `date`, or `from`/`to` | `500 Server Error` |
| `type=all` | the local rows only, the same answer as `type=local` |

**The raw form (`date=`)** is a flat list in `data`, one row for each investor type × sector × market:

```
{"date":"2026-12-10","market":"REG","client":"FOREIGN CORPORATES","sector":"All other Sectors",
 "sector_code":"S1111","buy_vol":2746924,"buy_val":52409454,"sell_vol":-368818,"sell_val":-72730395,
 "net_vol":…,"net_val":…,"usd":…,"is_foreign":true}
```

- Values are in **PKR** and volumes in **shares**. Sells are negative. `net_* = buy_* + sell_*` exactly, on all 165
  rows of 2026-12-10.
- `usd` is the net only, in whole US dollars at the day's rate (276.002 PKR on 2026-12-10). The rows carry no US$
  buy or sell figures.
- `client` gives the three foreign types separately (Foreign Corporates, Foreign Individual, Overseas Pakistani).
  SCS's sector table merges them into one `FIPI` line. `is_foreign` marks them. There are 8 local types, the same
  as SCS.
- `sector` uses the same 11 names as SCS, without the " (mn$)" suffix. `sector_code` is **NCCPL's** code
  (`S0005` Cement, `S0026` Commercial Banks, `S1111` All other Sectors). It is not PSX's code (`0804` is Cement
  there), so a stock is still matched to its NCCPL sector by name.
- `market` is `REG`, `FUT`, `GEM`, `NDM` or `BNB`. It is **empty** on older days (2022-06-01 and 2020-06-01, where
  2024-06-03 has it). The history goes back to at least 2020-06-01.

**The summed form (`period=`)** is `{date, vol, val, usd, details[{client, sector, vol, val, usd}]}`. It is net
only and summed over all markets. `details` adds up exactly to the entry's `vol`, `val` and `usd`.

### Checked against SCS

| Check | Days | Result |
| --- | --- | --- |
| `period=10d`: each investor type's PKR net against SCS `loadfipi`/`loadlipi` summed over **all** markets (futures included) | 2026-12-14, -10, -01 | equal within ±7 PKR (rounding) |
| `period=10d`: sector × type net US$ against SCS `loadfipisector` | the same three | equal to the dollar: 86, 90 and 87 rows, no row missing on either side |
| `date=2026-12-10`: each type × market's buy and sell volume and value against SCS `loadfipi`/`loadlipi` | 2026-12-10 | **identical** in all 32 groups. Net within ±3 PKR |
| `date=2026-12-10`: sector × type gross volumes against SCS `loadfipisector` | 2026-12-10 | identical, except 6 NDM rows where one investor type both bought and sold the same shares (net zero). SCS's sector table leaves those out and this source keeps them (up to 0.23 mn shares). Net US$ equal |
| foreign net + local net | all ten days | about zero (a few PKR) each day, as it must be |

### What a switch would change

- **Two requests a day** (`type=foreign` and `type=local` with `date=`) instead of three. One row shape carries what
  the three SCS tables carry, plus sector by market and the individual foreign types.
- **`InvestorTypeFlow` maps exactly:** group the rows by client and market.
- **`SectorInvestorFlow` does not map exactly.** Its buy and sell figures are US$ millions, and this source gives
  US$ for the net only. Converting PKR at the implied rate came out about 0.001% off SCS (1.313230 against 1.313242
  US$ mn, FIPI in Commercial Banks), so a switch should carry the sector figures in PKR rather than derive US$.
- **It needs the broker's research sign-in, which SCS does not.** Each agent reads with its own login, the token the
  chart and the Dividends tab already hold. Without one, there are no figures. On a hosting machine this means it
  cannot go through the shared `stockji-psx` cache; every agent asks for itself. The calls count against the
  research client's per-minute limit. ahl-analytics-api.md records a burst of about 25 calls in a few seconds
  turning into `401` answers.
- **Licensing:** this comes from the broker's own research vendor, under the account holder's login, where SCS is an
  unofficial republication. It is still NCCPL's data. The vendor's terms are not checked.
- **Measured on AHL only.** AKD and JS run the same CapitalStake dashboard (`akd.capitalstake.com` for AKD), and
  Foundation can sign in to it as well. Whether the endpoint answers for those houses is not measured.

## Open

- **Where users see it:** an edition's UI draws it from these two routes. No chat tool reads them yet.
- **Licensing.** The data is NCCPL's. Before customers see it, a data licence from NCCPL or a broker
  partner should replace SCS.
