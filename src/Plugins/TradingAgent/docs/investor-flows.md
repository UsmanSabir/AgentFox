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

**How far back:** single-date queries answer from **Mon 18 Jul 2016** (all three tables; probed 2026-12-15,
nothing on any earlier date tried back to Oct 2015). Later years have the odd empty weekday besides holidays
(1 Sep 2016, for one).

## A day served twice

**The source can answer a trading day with an earlier day's figures.** Measured 2026-12-15: SCS Trade
answered **3 Dec 2026** with **1 Dec 2026**'s rows on all three tables. `loadfipisector` and `loadfipi`
were byte-identical. `loadlipi` had the same 24 rows in another order, so a hash of the raw body missed it.
A range query over those dates contains the same repeat, and so does any PDF export of the range.

The client therefore checks every day against the **10 trading days before it** before serving it
(`InvestorFlowIntegrity`). It runs two independent checks on each table:

- **Content hash.** The rows are parsed, each row is written with its fields in name order and every
  number rounded to 6 places, the rows are sorted by that text, and the result is hashed (SHA-256). Row
  order, field order, float tails and numbers sent as text cannot hide a repeat.
- **Net by type.** Each investor type's net is summed. The check matches when every type's total equals an
  earlier day's, and at least one total is not zero. This would still catch a repeat whose rows had been
  re-cut.

A match on **any** table withholds the whole day. Its tables disagree about which day they describe, so
there are no figures to show. A day is compared only with **earlier** days: when two days carry the same
figures, the later one is the one the source failed to update. Tables with no rows are never compared.

A withheld day is a **quarantine**, a known gap, **never zero flow**:

- It carries no rows. It is in no total, not in `publishedDays`/`days`, and not in `notPublished`.
- Both route answers list it in `quarantined[]` as `{ date, repeatOf, evidence[], checks[] }`. `repeatOf`
  is the earliest matching day; `evidence` says in words what matched, table by table, and `checks` gives
  the same as codes (`loadfipi:content-hash`, `loadlipi:net-by-type`, …).
- The latest-day answer passes over a withheld day to the one before it, and lists the day it passed.
- Anything counting days in a row (the panel's selling streak, the Portfolio review's runs) skips the
  day. It must not read the gap as a day without flow, which would end every streak at it.
- It is logged at Warning once, when the day is first judged a repeat:
  `[InvestorFlows] 2026-12-03 withheld: the source served 2026-12-01's figures for it (…)`.
- Nothing is interpolated or made up for it. If the source corrects the day before it settles (below),
  the next read serves the correction.

**The cost:** checking a day means comparing it with the 10 trading days before it. Those are read from
the store (below), and fetched only when one is missing, so a day is 3 requests once its neighbours are
stored. An earlier day that cannot be read is left out of the comparison. That weakens one check; it does
not withhold the day, and the verdict is not final until every neighbour has been read.

**Backfill, 2026-12-15** (16 Nov – 15 Dec 2026 through the real client, plus the 10 trading days before
16 Nov): **one** day withheld, 3 Dec as a repeat of 1 Dec, matched by both checks on all three tables.

## Day states

Every trading day from 18 Jul 2016 has one of five states, and they are never folded into one another.
Only a **valid** day has figures. None of the others is zero flow, and nothing is interpolated for any of
them.

| state | meaning | in the route answers |
| --- | --- | --- |
| `Valid` | figures that passed both checks | `publishedDays[]`, the totals, `days[]` |
| `Quarantined` | the source served an earlier day's figures (above) | `quarantined[]` |
| `Absent` | the source answered empty on a day PSX traded (1 Sep 2016, for one) | `absent[]` |
| `Closed` | the source answered empty and PSX did not trade either: a holiday the calendar does not know | in no list |
| `Pending` | empty, and not yet known which of the two: today before the evening release, or PSX could not be read | `notPublished[]` |

**Absent or closed is decided by PSX's own market data**, not by the calendar, which knows weekends and the
configured holidays only. An empty day is checked against PSX's historical market day for that date
(`PsxDataClient`, POST `/historical`): rows mean PSX traded, so the day is absent; no rows, asked once more
two seconds later in case the first answer was throttled, mean it did not, so the day is closed. Measured
2026-12-15: 1 Sep 2016 has 406 PSX rows, 12–13 Sep 2016 (Eid) have none. If PSX cannot be read the day
stays pending and is asked again on a later read. Days the calendar already marks as weekends or holidays,
future days and days before 18 Jul 2016 are never asked at all and carry no state.

## Storage and settled days

Days are **stored in the trading database**, beside the ledger (`SqliteTradingRepository`), so a restart
keeps them and history reaches back years. Three tables:

- `investor_flow_tables`, one row per day and table: the parsed rows (gzipped JSON), the row count, the
  canonical content hash, the net by investor type, when it was fetched, and that table's verdict
  (`rows`, `empty`, or `repeat`).
- `investor_flow_days`, one row per day: when it was fetched, whether it is settled, and the day's
  verdict: state, `repeatOf`, evidence, check codes, whether PSX traded, when it was judged, and whether the
  verdict is final.
- `investor_flow_fills`, one row per gap day filled from the broker's research service: the two answers as served
  (gzipped), whose they are and when they were fetched. Kept with its day, never replaced ("Filling a gap from the research
  service", below).

**A day is settled `InvestorFlowsSettledAfterDays` PSX calendar days after its date (default 7).** A
settled day's tables are **immutable**: they are never fetched again and a save over them is refused. A
day is fetched once more when it first becomes settleable, so the copy that becomes permanent is one taken
after that window, not on the evening of release. Before then a stored day is refetched when its copy has
aged: after 30 minutes for a day within 3 days of today (it may still be published or corrected), after 12
hours otherwise. A refetch that fails serves the stored copy.

Seven days because NCCPL releases a day the same evening, and corrections, where they happen, come in the
following days. The one repeat measured so far (3 Dec 2026) was still served 12 days later, so a source
that never corrects itself is settled as it is, and its verdict says so.

**A verdict is final** once the day and all 10 neighbours it was compared with are stored and settled
(and, for an empty day, PSX answered). A final verdict is never recomputed or overwritten.

**Retention (§0.1):** no age limit. The store is bounded by the calendar: about 250 trading days a year at
about 5 KB a day gzipped, so about 13 MB for the ten years since 2016. Nothing sweeps it; deleting the
trading database deletes it.

## Requests

- **One day at a time, three requests for each day.** Every agent behind a shared cache therefore asks
  the same questions.
- **Days not asked at all:** days the market calendar says were not traded, future days, days before 18 Jul
  2016, and stored days that are settled or still fresh (above).
- **At most two requests in flight per agent**, and one fetch per day at a time however many readers ask.
  A period is at most **31 days**.
- **A failed fetch is remembered for 5 minutes** (at most 400 days), so a broken site is not asked again
  on every read. That memory is the only thing held in memory; a restart drops it.

**Hosted agents** set `Plugins__TradingAgent__InvestorFlowsBaseUrl=http://stockji-psx:8081`, which points
them at the hosting machine's shared cache (premium `deploy/hosted/vm/psx/nginx.conf`). The site then sees
one client however many agents run. On-prem and desktop agents ask scstrade.com directly. One user is a
few requests a day.

## Settings

| option | default | |
| --- | --- | --- |
| `InvestorFlowsEnabled` | `true` | off: the route answers `enabled: false` and nothing is asked |
| `InvestorFlowsBaseUrl` | `https://scstrade.com` | the shared cache's address on a hosting machine |
| `InvestorFlowsSettledAfterDays` | `7` | PSX calendar days after which a stored day is settled and never fetched again (at least 1) |

## The route

`GET /trading/investor-flows`

- **No dates:** the latest published day, looking back up to 10 days. The answer is
  `{ enabled, available, source, today, latest: { date, sectors[], investors[], published, quarantine }, quarantined[], absent[] }`.
  `quarantined[]` and `absent[]` list any withheld or absent day passed over on the way.
- **`?from=yyyy-MM-dd&to=yyyy-MM-dd`** (either one alone means that single day): the period's
  `sectorTotals[]` and `investorTotals[]`, plus `publishedDays[]`, `notPublished[]` (pending days),
  `quarantined[]` (days withheld as repeats) and `absent[]` (days the source left empty while PSX traded).
  The last three are in no total. A closed day is in no list. Add `daily=true` to also get each day's rows
  in `days[]`.
- **When the site fails:** `available: false` with `error` and `retryAfterUtc`. A bad date or a range
  over 31 days answers 400.

`GET /trading/investor-flows/coverage?from=&to=` reports what the store holds, and reads nothing from the
site: `{ enabled, coverage, backfill }`. `coverage` counts the trading days in the range (the calendar's,
less any found closed), how many are valid, quarantined, absent, pending and not yet read, the quarantine
rate (quarantined ÷ days with figures), the same per year, the quarantined and absent dates, and a one-line
`headline`. Defaults: 18 Jul 2016 to today. `backfill` is the backfill job's progress.

`POST /trading/investor-flows/backfill?from=&to=` starts the backfill (`InvestorFlowBackfillRunner`) in the
background and answers at once: `{ enabled, started, backfill }`; `started: false` means one is already
running. Defaults: 18 Jul 2016 to today.

`GET /trading/investor-flows/sector?symbol=XYZ` answers a stock's PSX sector:
`{ enabled, available, symbol, sectorCode, sectorName }`. It exists for a view that shows how a stock's
sector traded, since NCCPL publishes flows by sector and never by stock. It is read from the shared,
briefly cached PSX market watch, so it adds no upstream read. `available: false` means the market watch
lists no sector for that symbol, or could not be read.

The caller decides which NCCPL sector the stock falls under, by matching names against the sectors in the
reading it shows ("Oil & Gas" and "Oil and Gas" compare equal). NCCPL names about ten sectors and groups
every other sector as "All other Sectors".

## Backfill and coverage

The backfill walks every trading day in its range, oldest first, through the same read path as the route,
so every day is stored, checked against its neighbours and judged exactly as a live read would.

- **Resumable.** A day whose verdict is final is skipped without a request, so stopping it (a restart, a
  cancel, a failure run) and starting it again carries on where it stopped.
- **Rate-limited:** 1 second after each day that needed a fetch, 15 seconds after a failure, and it stops
  after 6 failures in a row. A full run from 2016 is about 2,700 trading days, about 8,100 requests to
  the site plus one or two PSX reads per empty day.
- **Not on a timer.** It runs only when someone posts the route. Every hosted agent running it would
  multiply those requests against an unofficial source.
- **It ends on the coverage report**, logged at Warning: `[InvestorFlows] Backfill complete. {headline}`.
  The coverage is the headline because it decides whether anything calibrated on these figures needs
  rebuilding: a quarantine or absence rate that is not negligible in a calibration window means that
  window's figures were not what they seemed.

### Coverage, 2026-12-15

The first full run (18 Jul 2016 – 15 Dec 2026), read back from the store without refetching anything:

| | days |
| --- | --- |
| trading days | 2,581 |
| valid | 2,565 |
| quarantined | 3 (0.12% of the days with figures) |
| absent | 9 (0.35%) |
| unread | 3: 19 Apr 2019, 19 Jun 2020, 3 Nov 2020. The source answers HTTP 500 for them, every time |
| pending | 1 (today) |
| holidays found from PSX's data | 136 weekdays the calendar does not know |

Over 1 Nov 2025 – 11 Dec 2026: 277 trading days, 276 valid and 1 quarantined (3 Dec 2026). Over 2022 – 11 Dec
2026: 1,225 trading days, 1,219 valid, 2 quarantined and 4 absent.

**The quarantined days:**

| day | copied from | back | tables matched |
| --- | --- | --- | --- |
| Fri 4 Dec 2020 | Thu 3 Dec 2020 | 1 trading day | `loadlipi` only, both checks |
| Wed 5 Jun 2024 | Tue 4 Jun 2024 | 1 trading day | `loadlipi` only, both checks |
| Thu 3 Dec 2026 | Tue 1 Dec 2026 | 2 trading days, past a valid 2 Dec | all three, all six checks |

**Absent:** 1 Sep 2016, 13 Mar 2018, 17 Feb 2020, 6 Nov 2020, 14 Oct 2021, 3 Mar 2022, 6 and 8 Mar 2023,
8 Dec 2023. None since.

**What the profile shows:**

- Every quarantined, absent and unread day stands alone, between valid days. No two are adjacent, and the
  quarantined days are 620 and 864 trading days apart.
- No quarantined or absent day is next to a holiday: the quarantined days are all 3 or more trading days from one,
  and the absent ones 2 or more. Weekday and position in the month show nothing that 3 events could support.
- Every copy came from the last one or two published days. A 10-day lookback is far more than that needs.
- So the source does not corrupt figures at random. It sometimes serves its previous publication for a day,
  either one table left unrefreshed (2020, 2024) or a whole day filed under the wrong date (2026). It is
  rare, about one day in two or three years, isolated, and has no calendar trigger, so it cannot be
  predicted for a given day. It can only be caught, which the check does. Absent and HTTP 500 days look like
  separate failures, with no visible link to the repeats.

**Check strength.** 838 of the 2,568 days with figures were compared with fewer than 10 earlier days with
figures. Ten of them, 18–29 Jul 2016, had fewer than 10 earlier days at all: 18 Jul was compared with none, 19
Jul with one. The other 828 lost slots to holidays the calendar does not know this far back and to absent
days, because the lookback takes the calendar's trading days. For the copies seen so far, a lag of 1 or 2,
only 18 Jul 2016, and 19 Jul 2016 for a lag of 2, could have been missed.

**Final verdicts:** 2,545 of 2,578. The rest are the 28 days that compare with an unread day (up to ten after each),
whose comparison is incomplete until it is read, the four days not yet settled, and today.

## Alternate source: the broker's research service (measured 2026-12-15; fills gaps since 2026-12-23)

The broker research dashboard (CapitalStake, the same site behind the chart's daily bars and the Dividends tab) serves
the same NCCPL tables. Measured on AHL (`ahl.capitalstake.com`) on 2026-12-15 at about 12:30 PKT. It FILLS a day SCS
repeated or left empty (the next section); SCS stays the source of every other day. This section is the measurements a
full switch would start from.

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
- **Measured on AHL and AKD.** AKD (`akd.capitalstake.com`) answered 1–4 Dec 2026 on 2026-12-23 with figures identical to
  AHL's to the rupee, 3 Dec included. JS runs the same dashboard and Foundation can sign in to it as well; whether the
  endpoint answers for those two is not measured.

## Filling a gap from the research service

**SCS's repeat is SCS's own, and the research service has the day.** Measured 2026-12-23 on AHL, from a signed-in dashboard
tab: for 3 Dec 2026, which SCS answers with 1 Dec's rows, the research service served figures of its own, different from 1
and 2 Dec (foreign +US$ 1.57 M, +PKR 432.8 M; individuals +PKR 4,452 M), which agree with another site republishing NCCPL
(+US$ 1.57 M, +PKR 433 M, individuals +US$ 16.1 M). Its 1, 2 and 4 Dec agree with what SCS served for those days.

So a past day judged **quarantined** (a repeat) or **absent** (empty though PSX traded) is asked of the research service once
(`InvestorFlowClient`, `IInvestorFlowFillSource`, `ResearchFlowFillSource`; two requests, `type=foreign` and `type=local` with
`date=`), under the agent's own research sign-in:

- **The answer gets the same repeat check** as every day (`InvestorFlowFill.RepeatsEarlier`): if its rupee net per investor type
  matches an earlier day's (the ten before it, and the day's own SCS copy) within 100 PKR on every type, with two or more types
  that moved, it is the same repeat and fills nothing.
- **Kept beside the day, never in place of its tables** (`investor_flow_fills`: the two answers as served, gzipped; the first fill
  kept for a day is kept for good, with its day, no age limit). SCS's tables stay as they were, the evidence of why the day
  needed filling, and the day's verdict stays `quarantined` or `absent` in the store and in the coverage report.
- **Readers see a day of figures**: `state` `valid`, `filledFrom` naming the research service, in every total, and listed under
  `filled` on `/investor-flows` (and no longer under `quarantined` or `absent`).
- **Mapping** (`InvestorFlowFill.Parse`): the market tables group the rows by investor type and market, exactly; the sector table
  merges the three foreign types into one `FIPI` line, as SCS gives it. The research service gives US$ for the net only, so buy and
  sell US$ use the day's own rate (rupee nets over US$ nets across the day's rows), within about 0.001% of SCS (2026-12-15).
- **Nothing to fill with, nothing filled**: no research sign-in, a refusal, an empty answer or a shape this client does not read
  leaves the day a gap. A day the source gave nothing usable for is not asked again for six hours (`FillRetry`; memory only,
  bounded like the failure memory). Days before the research service's history (it reaches at least 2020-06-01) answer empty.
- **Measured on AHL and AKD** (2026-12-23: AKD served 3 Dec identically to AHL). Not measured for JS or Foundation; on a
  house where the endpoint does not answer, nothing changes.

## Open

- **Where users see it:** an edition's UI draws it from these two routes. No chat tool reads them yet.
- **Licensing.** The data is NCCPL's. Before customers see it, a data licence from NCCPL or a broker
  partner should replace SCS.
