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

## Open

- **Where users see it:** an edition's UI draws it from these two routes. No chat tool reads them yet.
- **Licensing.** The data is NCCPL's. Before customers see it, a data licence from NCCPL or a broker
  partner should replace SCS.
