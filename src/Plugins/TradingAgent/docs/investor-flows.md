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
keeps them and history reaches back years. Two tables:

- `investor_flow_tables`, one row per day and table: the parsed rows (gzipped JSON), the row count, the
  canonical content hash, the net by investor type, when it was fetched, and that table's verdict
  (`rows`, `empty`, or `repeat`).
- `investor_flow_days`, one row per day: when it was fetched, whether it is settled, and the day's
  verdict: state, `repeatOf`, evidence, check codes, whether PSX traded, when it was judged, and whether the
  verdict is final.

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

## Open

- **Where users see it:** an edition's UI draws it from these two routes. No chat tool reads them yet.
- **Licensing.** The data is NCCPL's. Before customers see it, a data licence from NCCPL or a broker
  partner should replace SCS.
