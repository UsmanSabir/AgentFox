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
- Both route answers list it in `quarantined[]` as `{ date, repeatOf, evidence[] }`. `repeatOf` is the
  earliest matching day; `evidence` names each check that matched, table by table.
- The latest-day answer passes over a withheld day to the one before it, and lists the day it passed.
- Anything counting days in a row (the panel's selling streak, the Portfolio review's runs) skips the
  day. It must not read the gap as a day without flow, which would end every streak at it.
- It is logged once per cached answer at Warning:
  `[InvestorFlows] 2026-12-03 withheld: the source served 2026-12-01's figures for it (…)`.
- Nothing is interpolated or made up for it. If the source corrects the day, the next read after its
  cache entry expires serves it.

**The cost:** checking a day means reading the 10 trading days before it, and those reads are cached like
any other day. A cold single day is 11 days × 3 requests where it was 3, and a cold month is about 31 × 3
where it was about 21 × 3. A settled day is then kept 12 h, and hosted agents share one cache for the
site. An earlier day that cannot be read is left out of the comparison. That weakens one check; it does
not withhold the day. It is asked again after its failure expires.

**Backfill, 2026-12-15** (16 Nov – 15 Dec 2026 through the real client, plus the 10 trading days before
16 Nov): **one** day withheld, 3 Dec as a repeat of 1 Dec, matched by both checks on all three tables.

## Requests and caching

- **One day at a time, three requests for each day.** Every agent behind a shared cache therefore asks
  the same questions.
- **Days not asked at all:** days the market calendar says were not traded, and future days. They are
  answered empty.
- **At most two requests in flight per agent.** A period is at most **31 days**.
- **Every day is also compared with the 10 trading days before it** (see "A day served twice"), which are
  read and cached like any other day.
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
  `{ enabled, available, source, today, latest: { date, sectors[], investors[], published, quarantine }, quarantined[] }`.
  `quarantined[]` lists any withheld day passed over on the way.
- **`?from=yyyy-MM-dd&to=yyyy-MM-dd`** (either one alone means that single day): the period's
  `sectorTotals[]` and `investorTotals[]`, plus `publishedDays[]`, `notPublished[]` (trading days with
  nothing yet) and `quarantined[]` (days withheld as repeats, in neither list nor any total). Add
  `daily=true` to also get each day's rows in `days[]`.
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

## Open

- **Where users see it:** an edition's UI draws it from these two routes. No chat tool reads them yet.
- **Licensing.** The data is NCCPL's. Before customers see it, a data licence from NCCPL or a broker
  partner should replace SCS.
