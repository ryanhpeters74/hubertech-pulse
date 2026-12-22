# Hubertech.Pulse

A local, modular dashboard for Windows: a **.NET 10 Minimal API + SQLite** backend and a **standalone Angular** SPA (signals, zoneless, no UI component library), built to **WCAG 2.1 AA**. It runs on your machine at `http://127.0.0.1:5180` when you want it and needs no cloud host, domain or Docker.

| Path | What it is |
| --- | --- |
| `Hubertech.Pulse.sln` | Solution (API + tests) |
| `global.json` | Pins the .NET 10 SDK |
| `src/Hubertech.Pulse.Api/` | Minimal API, EF Core (SQLite); serves the SPA from `wwwroot` |
| `src/hubertech-pulse-web/` | Angular SPA (`npm run build` writes into the API's `wwwroot`) |
| `tests/Hubertech.Pulse.Tests/` | xUnit + `WebApplicationFactory<Program>` (unit, module and cross-module integration tests) |
| `scripts/start-pulse.ps1` | Windows PowerShell 5.1 launcher |
| `artifacts/api-release/` | Published API used by the launcher (gitignored) |

Modules: **Autodesk Pulse** (`/autodesk`), **Deep Recipes** (`/recipes`), **RF Bench** (`/rf`).

## Launch (Windows PowerShell 5.1)

Requires the .NET 10 SDK and Node.js/npm on `PATH`. Run from the repository root.

```powershell
# First run / standard launch: builds the UI and publishes the API only if their output is missing
powershell -ExecutionPolicy Bypass -File .\scripts\start-pulse.ps1

# Rebuild UI + API (after pulling or editing code), then launch
powershell -ExecutionPolicy Bypass -File .\scripts\start-pulse.ps1 -Rebuild

# Custom port (1024-65535)
powershell -ExecutionPolicy Bypass -File .\scripts\start-pulse.ps1 -Port 5181

# Don't open the browser (e.g. a rebuild check); Ctrl+C stops the API and frees the port
powershell -ExecutionPolicy Bypass -File .\scripts\start-pulse.ps1 -Rebuild -NoBrowser

# Online-safe SQLite backup while the app is running (loopback only)
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:5180/api/system/backup
```

The launcher:

1. Builds the SPA with `npm run build -- --configuration production`, using the output path from `angular.json`. Stale bundles are cleared from `wwwroot` first. If `node_modules` is missing, it runs `npm ci` first.
2. Publishes the API in Release to `artifacts\api-release`. Its `wwwroot` is replaced each time, so it holds exactly the current UI build, MapLibre assets included.
3. Runs `dotnet Hubertech.Pulse.Api.dll --urls http://127.0.0.1:<Port>` directly, not `dotnet run`, then waits up to 30 s for `/health`.
4. Opens the browser and prints the URL, PID, database path and backup command.

**Ctrl+C** stops the API. If the port is busy or the API fails to start, the launcher exits non-zero with a message.

Without `-Rebuild`, an existing build is reused. Pass `-Rebuild` after changing code.

**First run needs no setup.** The database is created at `%LOCALAPPDATA%\Hubertech.Pulse\hubertech_pulse.db` and migrated automatically. Each module then fills itself in the background, without a click: Autodesk Pulse syncs its built-in feeds and runs Stack Overflow and GitHub discovery, Deep Recipes crawls its 3 built-in sources and searches Marginalia, and RF Bench loads the sdr-list.xyz receiver registry and starts probing it. `GET /api/system/activity` and the Overview page show progress. Set `AutoDiscovery__Enabled=false` for a session with no outbound requests.

### Optional: higher discovery quotas

Everything works without keys. Set these as environment variables (or in `appsettings.json`) before launching to raise the external quotas:

| Variable | Effect |
| --- | --- |
| `DeepRecipes__Discovery__ApiKey` | A dedicated, free non-commercial Marginalia key (ask `contact@marginalia-search.com`). The default `public` key shares one rate-limited pool that often answers HTTP `503`. |
| `AutodeskPulse__StackExchange__ApiKey` | A Stack Exchange app key raises the anonymous quota from about 300 to 10,000 requests per day. |
| `AutodeskPulse__GitHub__Token` | A GitHub token raises repository search from 10 to 30 requests per minute. A token with no scopes is enough. |

```powershell
$env:DeepRecipes__Discovery__ApiKey = "your-marginalia-key"
$env:AutodeskPulse__StackExchange__ApiKey = "your-stackexchange-key"
$env:AutodeskPulse__GitHub__Token = "your-github-token"
powershell -ExecutionPolicy Bypass -File .\scripts\start-pulse.ps1
```

Keys are only sent to their own API and are never stored in the database or returned by any endpoint.

## Develop

```bash
# API on http://127.0.0.1:5180 (OpenAPI at /openapi/v1.json in Development)
dotnet run --project src/Hubertech.Pulse.Api --launch-profile http

# SPA dev server on http://localhost:4200, proxying /api and /health to the API (proxy.conf.json)
cd src/hubertech-pulse-web
npm install
npm start
```

## Verify

```bash
dotnet test Hubertech.Pulse.sln                # unit, module and cross-module integration tests
cd src/hubertech-pulse-web
npm run build                                  # production build into src/Hubertech.Pulse.Api/wwwroot
npm test                                       # Angular CLI unit tests (Vitest, headless, single run)
npm run check:contrast                         # WCAG contrast of every token pair in both themes
```

## Data and backups

- **Database:** `%LOCALAPPDATA%\Hubertech.Pulse\hubertech_pulse.db`, used when `ConnectionStrings:DefaultConnection` is empty (the default). It is outside the repository. SQLite runs in WAL mode, and every connection gets `busy_timeout=5000`.
- **Backups:** `POST /api/system/backup` writes a consistent `VACUUM INTO` snapshot to `%LOCALAPPDATA%\Hubertech.Pulse\backups\hubertech_pulse_<yyyyMMdd_HHmmss_fff>.db` while the app keeps running. Only callers on this machine (loopback) can request one; anyone else gets `403`.
- **Schema:** EF Core migrations in `src/Hubertech.Pulse.Api/Persistence/Migrations` apply automatically on startup and keep existing data.

## Endpoints

| Route | Purpose |
| --- | --- |
| `GET /health` | `200` with SQLite connectivity and UTC server time |
| `GET /api/dashboard/summary` | Aggregates every `IDashboardModuleSummaryProvider` (`autodesk`, `recipes`, `rf`) |
| `GET /api/search?q=&limit=20` | Fans out across every `ISearchProvider` (limit capped at 50) |
| `POST /api/system/backup` | Loopback only (`403` otherwise), rate-limited; returns `backupPath`, `sizeBytes`, `createdUtc`. `400` for in-memory databases |
| `GET /api/system/activity` | `{ autoDiscoveryEnabled, modules, updatedUtc }`: what background discovery/sync is doing now (`isRunning`, `phase`, `discovered`, `added`, `healed`, `quarantined`, `lastMessage`, `startedUtc`, `finishedUtc` per module). In memory only. The Overview page shows it as a strip of pills and polls every 3 s only while something is running. |

Client routes (`/autodesk`, `/recipes`, `/recipes/{id}`, `/rf`) get `wwwroot/index.html`. Unknown `/api/*` routes return a 404, never the SPA shell.

## Autodesk Pulse (`/autodesk`)

A hands-off aggregator of Autodesk developer content (Revit, AutoCAD, Civil 3D, APS, general): blog/news feeds, GitHub releases and Stack Overflow questions in one unified feed, which finds new sources and repairs broken ones by itself.

- **Diagnostics banner:** the Recipes page shows one inline banner when Marginalia is rate limited, when the last search had an error (shown verbatim), or when the last run admitted no recipes. In that last case it lists candidates found, pages inspected, and how many were blocked by robots.txt, had no recipe, or scored below the bar. **Sources & Health** repeats those counts for the last run, next to the quarantined and retired source counts.
- **Starter sources:** on first start, 8 built-in sources are added once each (`AutodeskStarterSources`): the Revit and AutoCAD blogs, two AEC Tech Drop tag feeds, and the `releases.atom` feeds of pyRevit, Autodesk revit-ifc, Dynamo and Nice3point RevitTemplates. Seeding is idempotent by normalized URL and never touches existing rows, pins or items. A starter source you delete, or one whose URL was healed, is not re-added. `AutodeskPulse:SeedBuiltInSources: false` turns this off. You can still list your own feeds in `AutodeskPulse:SeedFeeds`.
- **Discovery** runs after the startup catch-up when the last run is older than `DiscoveryIntervalHours` (6), then on that cadence while the app is open. **Discover now** (`POST /api/autodesk/discover`) runs it on demand. Progress appears in `/api/system/activity` and as the status badge on the page. It has three providers:
  - **Stack Overflow** (`StackExchangeSyncService`) reads `api.stackexchange.com/2.3/questions` for each configured tag, which arrives gzip-compressed. Each tag is a synthetic source (`Kind = StackExchange`), stored without the API key. Questions keep their votes, answer count and answered state, and a question listed under two tags is stored once. When `quota_remaining` falls below 20, requests pause until the next UTC day. A `backoff` field or throttle error pauses them for the seconds the API names. Both pauses are persisted. Without a key the API allows about 300 requests per day per IP. The default tags are verified slugs; there is deliberately no `civil-3d` tag, because Civil 3D questions are found through keyword classification.
  - **GitHub** (`GitHubDiscoveryService`) runs repository search (`/search/repositories`, 20 per query) for each `SearchQueries` entry. Non-fork, non-archived repos whose name, description or topics name a product or topic keyword are registered as **Candidates**, with their `https://github.com/{owner}/{repo}/releases.atom` URL. Searches are at least 7 s apart without a token (2 s with one), and only send `Authorization: Bearer` when a token is configured. A 403/429, `Retry-After` or `X-RateLimit-Remaining: 0` stops the run and pauses search until the reset; the next run resumes at the unanswered query. A candidate becomes Active on its first valid feed with at least one entry, and is Retired on 404/410 or when the feed is empty.
  - **Blog links** (`AutodeskBlogrollDiscoveryService`) fetches the pages of recently synced articles from Active blog feeds, capped and only where robots.txt allows. It collects outbound `<a href>` origins, skipping social, code and Q&A hosts and sites already tracked, and runs feed autodiscovery on each origin's home page (at most `MaxCandidatesPerRun` per run). A new feed joins only when at least `MinKeywordMatches` of its items name an Autodesk product or topic; otherwise it is **Quarantined** and none of its items reach the feed.
  - Every outbound request goes through `ResilientHttpFetcher` and `SafeUrlValidator`. Sources you delete are remembered and never rediscovered; adding the URL again by hand lifts that.
- **Quality score** (0–1, on each source) is 80% the share of recent items that name a product or topic keyword, plus 20% recency. Only blog-link-discovered sources are quarantined automatically for drifting off-topic (unless pinned). Curated and seeded sources only show the score.

- **Catch-up sync:** the app isn't always running. `AutoDiscovery:StartupDelaySeconds` (2 s) after start it syncs every enabled feed that is due (never synced or not within `SyncIntervalMinutes`, default 30, and past its backoff retry time), then repeats that check on a timer while the app stays open. **Sync all** ignores the interval. Each feed commits in its own short transaction, so closing the window mid-sync keeps every feed that already finished. Feeds only list recent posts, so anything that drops out of a feed while the app is closed can't be recovered.
- **Fetching:** goes through `ResilientHttpFetcher` on the `SafeUrlValidator` handler, with a 15 s timeout, a 5 MB cap (after gzip/deflate decompression) and `If-None-Match`/`If-Modified-Since`. A `304` counts as a successful sync. Redirects are followed by hand (at most 5) and every `Location` is DNS-checked before it is requested.
- **Self-healing:**
  - A `301`/`308` permanent redirect rewrites the stored feed URL, and the old address is kept in `healedFromUrl`/`healedUtc`.
  - If the new URL is already tracked by another source, this source is **Retired** as a duplicate. Its items stay; pinned sources are left as they are.
  - When an Active or Stale blog feed returns `404`/`410`, or fails for the third time in a row, the `<link rel="alternate">` feeds on its `SiteRootUrl` (or its origin) are checked, and a working one replaces the URL.
- **Backoff and lifecycle:** an unproven Candidate that fails 3 times is Retired. Otherwise, failures are retried after 15 min, 1 h, 4 h, 12 h, 24 h, 72 h, then every 7 days. 3 failures in a row make a feed **Stale**; 8, or a URL that stops serving a feed, **Quarantined**; 14 days quarantined, **Retired** (never synced in the background again). A feed whose newest post is older than `AutoDiscovery:DormancyDays` is also Stale. Any successful sync restores **Active**, unless most of its entries lack a title or link. Feeds you pin (`PATCH /api/autodesk/sources/{id}` with `userPinned: true`) are never quarantined or retired automatically. `PATCH` with `state: "Active"` reinstates or approves a source and clears its failure history; `state: "Retired"` retires it. **Sync** and **Sync all** ignore backoff and work in every state. XML is parsed with DTDs prohibited, and HTML is reduced to plain text before it is stored.
- **Classification:** products, versions and topics come from `AutodeskPulse:ProductKeywords`, `Versions` and `TopicKeywords`, matched as whole words, case-insensitively. A feed's default products are always added to its posts. A post that matches nothing is tagged `General`.
- **Search:** an SQLite FTS5 index, `autodesk_pulse_items_fts`, is kept in step inside the same transaction as each item write. Every search term is quoted, so input such as `C#`, `AcDb.Line` or `Transaction.Commit` can never produce an FTS syntax error.
- **UI:**
  - The unified feed has filter chips for Channel (All, Blogs & News, Stack Overflow, GitHub Releases), Product, Version and Topic, plus Unread and Bookmarked chips.
  - Stack Overflow cards show votes, answers and an Answered/Unanswered badge.
  - The live badge beside the title polls `/api/system/activity` every 3 s, and only while work is running.
  - **Sources & Health** lists every source with a state badge, its origin, healing and last-error details, quality, failures and next retry. It has Pin, Reinstate/Approve and Retire controls, a state filter, the discovery panel and the manual add form.
- **Keyboard (Feed tab, outside text fields):** `j`/`k` move between items, `m` toggles read, `b` toggles bookmark, `o` opens the item. You can turn these shortcuts off on the page; WCAG 2.1.4 requires that for single-key shortcuts.

| Route | Purpose |
| --- | --- |
| `GET /api/autodesk/config`, `/stats` | Filter options from configuration; unread/bookmark/feed counts |
| `GET/POST /api/autodesk/sources`, `PATCH/DELETE /sources/{id}`, `POST /sources/{id}/sync` | Manage sources. `GET` takes `?state=` (comma-separated lifecycle states) and returns `state`, `originChannel`, `channel`, `discoveredVia`, `lastHttpStatus`, `qualityScore`, `userPinned`, `siteRootUrl`, `healedFromUrl` and the backoff fields. `PATCH` also takes `userPinned` and `state` (`Active` or `Retired`). A new URL must pass `SafeUrlValidator` (DNS-checked). |
| `GET /api/autodesk/discovery` | Discovery settings and status. It reports whether a key or token is set, never its value. |
| `POST /api/autodesk/discover` | Starts discovery in the background: `202`, or `409` if a run is already going. Rate-limited. |
| `POST /api/autodesk/sync` | Sync all enabled feeds now |
| `GET /api/autodesk/items` | `q`, `product`/`version`/`tag` (comma-separated OR), `sourceId`, `channel` (`blogs`, `stackoverflow` or `github`), `unreadOnly`, `bookmarkedOnly`, `sinceUtc`, `sort`, `page`, `pageSize` (max 100). Items include `channel`, `scoreOrVotes`, `answerCount` and `isAnswered`. |
| `PATCH /api/autodesk/items/{id}`, `POST /items/mark-all-read` | Read/bookmark state |
| `GET/POST /api/autodesk/snippets`, `PUT/DELETE /snippets/{id}` | Saved code snippets (`product`, `language` filters) |

## Deep Recipes (`/recipes`)

A hands-off recipe aggregator. It finds clean recipe pages on small, independent sites, keeps those sites as sources, and ranks every recipe by an "anti-SEO" score. A recipe ranks higher when its recipe data is complete, its page is mostly text and its site is obscure. It ranks lower for script weight, ad and analytics trackers, link farms and long preambles. The page opens on recipe cards; **Discover from Web** searches now (custom keywords, or empty for the next automatic search), and **Sources & Health** holds the source table, manual sources, OPML import and maintenance.

**Discovery run** (`RecipeDiscoveryOrchestrator`; on launch when due, then every `DiscoveryIntervalHours`, or on request):

1. **Candidates** queued by the link graph last time are probed once. A page that advertises an RSS/Atom feed becomes a feed source; otherwise the page itself is read.
2. **Marginalia search** (`GET https://api2.marginalia-search.com/search`, HTTPS only) runs the least recently searched query from `Discovery:StarterQueries` (stored in `recipe_discovery_queries`). Its page advances only after a successful search, so restarts continue where they left off.
   - **Wiby fallback:** when Marginalia is rate limited, fails or returns nothing, the same query and page go to Wiby (`GET https://wiby.me/json/?q=…&p=…`), a keyless search engine for small, simple sites. Its hits go through the same admission checks below. The Marginalia page still does not advance. Turn it off with `Discovery:WibyFallbackEnabled: false`.
3. **Admission:** each result must pass `SafeUrlValidator` and robots.txt, contain ingredients and instructions, and score at least `MinAntiSeoScoreToAdmit` (45). Each admitted recipe is saved on its own. Its site becomes a source: a Candidate that turns Active at once, after one feed-autodiscovery probe of its home page.
4. **Link graph:** very clean pages (score 65 or more) suggest the sites they link to. Social, shopping, ad and tracker hosts are skipped, along with sites already known; robots.txt and `SafeUrlValidator` apply. Up to `LinkGraph:MaxNewDomainsPerRun` sites are queued as Candidates for the next run. A candidate that yields no recipe clean enough is retired.
5. **Freshness:** Active and Stale feed and sitemap sources older than `CrawlIntervalHours` are checked first. A 301/308 heals the stored URL; a 404/410 looks for the relocated feed on the site's home page. Then they are re-crawled. Failures back off (15 min to 7 days).
6. **Health:** every source's recipe count and average score are recomputed, then global scores (domain obscurity `1/log2(n+2)`). This also happens after **Stop discovery**. A source is quarantined when its average falls below the admission bar minus 10, or its pages average 3 or more tracker hits. Its unsaved recipes are hidden until you reinstate it. **Pinned** sources are never quarantined or retired automatically.

> **Marginalia API key.** The default key, `public`, is a shared, rate-limited pool that often answers **HTTP 429** ("QPM Limit Exceeded") or 503. Pulse retries up to 3 times, after 500 ms, 1 s and 2 s. After that it stores the exact status and the start of the response body as the query's last error (for example `HTTP 429: QPM Limit Exceeded`), asks Wiby instead, still refreshes your sources, and shows one banner on the Recipes page. For reliable discovery, request a free non-commercial key from **contact@marginalia-search.com** and set it in the environment, never in a file:
>
> ```powershell
> $env:DeepRecipes__Discovery__ApiKey = "your-key"
> ```

- **Diagnostics banner:** the Recipes page shows one inline banner when Marginalia is rate limited, when the last search had an error (shown verbatim), or when the last run admitted no recipes. In that last case it lists candidates found, pages inspected, and how many were blocked by robots.txt, had no recipe, or scored below the bar. **Sources & Health** repeats those counts for the last run, next to the quarantined and retired source counts.
- **Starter sources:** on first start, 3 built-in sources are added once each (`RecipeStarterSources`): Public Domain Recipes, based.cooking (sitemap) and Zero Waste Chef. They were picked because they score above the anti-SEO quarantine floor, so recipes appear even when Marginalia's shared key is rate limited. Big ad-heavy recipe blogs score 3–17 and are quarantined, so they make poor defaults. A starter you delete is not re-added. `DeepRecipes:SeedBuiltInSources: false` turns this off.
- **Canonical URLs:** a page's same-site `rel=canonical` is used to de-duplicate, except one that points every page at the bare home page (a template mistake that would merge all recipes into one).
- **Your own sources too:** add an RSS/Atom feed, XML sitemap or single page in **Sources & Health**, import OPML, or list them in `DeepRecipes:SeedSources`. They start Active and follow the same health rules.
- **Polite and safe:** robots.txt is honored (cached 24 h per origin). Requests to the same host are spaced at least 2 s apart, with at most 4 in flight overall. Each page has a 15 s timeout and a 2 MB cap. Every request goes through `SafeUrlValidator`'s connect-time filter, which also covers redirects and DNS rebinding.
- **Durable:** each recipe is saved in its own short write with a preliminary score, so **Stop crawl** or closing the console keeps everything already fetched. When a crawl finishes or you stop it, all scores are recomputed against current per-site counts. If the process was killed instead, **Recalculate scores** (`POST /api/recipes/recalculate-scores`) does the same.
- **Incremental:** feed and sitemap crawls skip pages already stored, so each crawl of up to `MaxPagesPerCrawl` pages (hard cap 100) moves further through the sitemap or feed.
- **Extraction:** schema.org JSON-LD comes first. It handles `@graph`, `HowToStep`, `HowToSection` and ISO 8601 durations. Pages without JSON-LD fall back to the content under "Ingredients" and "Instructions" / "Directions" / "Method" headings. Only plain text is stored; Cook mode loads no remote images and no markup from the source page.
- **Scoring:** the weights live in `DeepRecipes:RankingWeights`. Each recipe stores its score breakdown, which Cook mode shows.

| Route | Purpose |
| --- | --- |
| `GET /api/recipes/stats`, `GET /crawl-status` | Counts; crawls in progress |
| `GET/POST /api/recipes/seeds`, `PATCH/DELETE /seeds/{id}` | Manage seeds; URLs must pass `SafeUrlValidator` (DNS-checked) |
| `POST /api/recipes/seeds/import-opml` | OPML as the request body or a multipart upload (1 MB, DTDs rejected) |
| `GET /api/recipes/seeds?state=` | Filter by lifecycle state (`Candidate`, `Active`, `Stale`, `Quarantined`, `Retired`). Seeds include `state`, `discoveredVia`, `domainHost`, `avgAntiSeoScore`, `recipesYielded`, `userPinned` and failure/back-off fields. |
| `PATCH /api/recipes/seeds/{id}` | Also accepts `userPinned` and a `state` override (`Active` to reinstate, `Quarantined` or `Retired`). |
| `POST /api/recipes/discover` | Optional body `{ query, page, count }`; no query = next query in the rotation. `202`, or `409` while a run is going. Rate-limited. |
| `POST /api/recipes/discover/cancel` | Stop the current run (`204`); saved recipes stay. |
| `GET /api/recipes/discovery-status` | Running/phase, last and next run, last result, Marginalia 503 notice, next query and page, source counts by state. |
| `POST /seeds/{id}/crawl`, `POST /seeds/{id}/cancel` | Run a crawl and wait for the result (`409` if that seed is already crawling); stop it (`404` if it isn't running) |
| `POST /api/recipes/recalculate-scores` | Recompute every score |
| `GET /api/recipes` | `q`, `includeIngredients` / `excludeIngredients` (comma-separated substrings), `maxTotalMinutes`, `jsonLdOnly`, `minScore`, `savedOnly`, `sort` (`antiSeo`, `newest`, `fastest`, `obscurity`), `page`, `pageSize` (max 100) |
| `GET/PATCH/DELETE /api/recipes/{id}` | Recipe detail; `isSaved` |

## RF Bench (`/rf`)

**Live Receivers (default tab):**
- A self-populating WebSDR explorer. `RfReceiverDiscoveryService` pulls `RfBench:RegistryUrls` (falling back to `FallbackRegistryUrl`) every `RegistrySyncMinutes`. Every receiver host must pass `SafeUrlValidator`, which blocks loopback, private and link-local addresses.
- Receivers are keyed by `receiver_id`, otherwise by `host:port`. When one server lists several band receivers behind the same port (sdr-list.xyz does this, e.g. 80 m, 2 m and 70 cm), each is keyed `host:port/start-end` so that none is lost. Entries with the same host, port and range are treated as duplicates.
- It probes each receiver's web page every `ProbeIntervalSeconds` (HEAD, then a headers-only GET; never audio or I/Q), and prunes offline receivers not seen for `StalePruneDays`.
- The startup pass needs both `AutoDiscovery:Enabled` and `RfBench:AutoDiscoverOnStartup`. `POST /api/rf/receivers/refresh` runs a pass on demand.
- Routes:
  - `GET /api/rf/receivers`: filters `q`, `freqHz`, `minHz`/`maxHz`, `software`, `onlineOnly`, `hasOpenSlots`, `sort`, `tuneMode`, `fromGrid`.
  - `GET /api/rf/receivers/stats`
  - `POST /api/update_websdr`: NovaSDR/PhantomSDR-Plus direct push, rate-limited.
- The map is an offline SVG world map unless `RfBench:MapStyleUrl` is set. Its coastlines and country borders come from the bundled Natural Earth 1:110m data in the `world-atlas` package (decoded with `topojson-client`, projected with `d3-geo`), so drawing it makes no request. In that case MapLibre loads on demand and falls back to the SVG if the style fails.

**Spectrum View (second tab):**
- **Tune Live** appears on online UberSDR cards (`liveTuning` in the list, confirmed by `GET /api/rf/stream/capabilities?receiverId=`). It opens a live spectrum, waterfall and audio session in Spectrum View. **Open Receiver** stays on every card, and other stacks (KiwiSDR, OpenWebRX, WebSDR, PhantomSDR+, 9Z SDR+ …) are not relayed.
- **The relay:** `GET /api/rf/stream?receiverId=&freqHz=&mode=&audio=` is a WebSocket. It accepts loopback callers only (403 otherwise), and the browser names a receiver row, never a URL, so it is not an open proxy. The receiver address is DNS-checked first, and every upstream connection goes through the connect-time filter of `SafeUrlValidator`. The only redirect followed is http → https on the same host. Nothing is recorded, cached or written to disk.
- **One volunteer slot:** a session is one `POST /connection` check plus one audio and one spectrum socket under the same session id. At most `RfBench:Streaming:MaxConcurrentSessions` run at once (default 1, never more than 2); extra requests get 429. The upstream sockets close as soon as you press Stop, switch receiver, leave Spectrum View (unless **Keep listening** is ticked), leave RF Bench or close the tab, after `IdleTimeoutSeconds` without browser activity, or when the API shuts down.
- **Protocol:** the adapter (`Infrastructure/Rf/Streaming`) is a clean-room client written from a recorded wire specification; no UberSDR (GPL-3.0) code is copied. It uses audio protocol version 3 (`format=pcm-zstd`: zstd frames holding 16-bit PCM, decoded with ZstdSharp) and the float32 spectrum frames of `/ws/user-spectrum`. Modes: USB, LSB, AM, SAM, CWU, CWL, NFM, FM; the wide IQ modes need a station password and are not offered. Refusals are shown as Slot Full, Auth Required, Rate Limited, Refused or Offline.
- **Audio** starts only when you press **Play Audio** (browsers require a click). Until then the relay asks for spectrum only. Audio plays through Web Audio at the station sample rate (usually 12 kHz) with a 200 ms jitter buffer.
- **Simulated Demo Signal:** a generated 40 m band that runs entirely in the browser, for trying the controls offline (for example with `AutoDiscovery:Enabled=false` or no network). It is always badged as simulated. If the relay or the receiver cannot be reached, Spectrum View says so and offers the demo.
- Adapters implement `IReceiverStreamAdapter` and are found through `ReceiverStreamAdapterRegistry`, so another stack can be added without changing the endpoint or the UI.

**V3 Bench & Logs (last tab):**

Offline bench tools for an RTL-SDR Blog V3 and the Hubertech.SdrSuite modules. **This tab makes no network requests:** it polls nothing, proxies nothing and loads no map tiles or map library. Its plot is an inline SVG drawn in the browser: a graticule over the same bundled coastlines as the receiver map. (The network activity of RF Bench is all in the Live Receivers and Spectrum View tabs above.)

- **V3 frequency check:** below 500 kHz or above 1,766 MHz is out of range. 500 kHz–24 MHz uses Q-branch direct sampling: there is a 25 MHz low-pass filter and no hardware gain control, and near 14.4 MHz you get a Nyquist mirroring warning that gives the image frequency. 24–1,766 MHz uses the R820T2/R860 quadrature tuner: 2.4 MSPS maximum stable (4.8 MB/s over USB) and a 1 PPM TCXO. Within 5 MHz of the 1420.405751 MHz hydrogen line you are reminded that you need a dish or horn and an LNA on the 4.5 V bias-tee (180 mA max). The check also lists overlapping SdrSuite allocations with their dipole suitability.
- **QTH calculator:** converts 4- and 6-character Maidenhead locators to their centre point, and gives the distance (Haversine, km and mi) and initial bearing from your home grid. The home grid is saved in the browser; it defaults to `RfBench:HomeGrid`.
- **Band plan:** the 10 SdrSuite allocations are seeded on startup, keyed by (module, label). Missing rows are added and existing rows are never duplicated or reverted. `POST /api/rf/bands/import` upserts a JSON array.
- **Logbook:** add captures by hand or import CSV or JSON. Each row with a grid locator gets latitude, longitude, distance and bearing from the `homeGrid` query parameter, or from `RfBench:HomeGrid` when that parameter is absent. Valid rows are saved even when others fail, and the response lists each bad row (the CSV line number, header = 1; or the JSON array position).
- **Bookmarks:** each URL is checked by `SafeUrlValidator` when saved: scheme, no credentials, and DNS must resolve to public addresses. The server never fetches it. Links open in a new tab with `rel="noopener noreferrer"`.

| Route | Purpose |
| --- | --- |
| `GET /api/rf/config` | `defaultHomeGrid` (or `null`), module names, dipole suitability values |
| `GET /api/rf/grid?locator=&from=` | Locator centre; distance and bearing from `from` or the configured home grid |
| `GET /api/rf/grid/encode?lat=&lon=` | Six-character locator |
| `GET /api/rf/v3-check?freqHz=` | Tuner mode, warnings, notes, overlapping bands |
| `GET /api/rf/bands?freqHz=&module=&suitability=` | Allocations (overlap is inclusive) |
| `POST /api/rf/bands/import` | JSON array (1 MB), upsert by module and label |
| `GET /api/rf/logs` | `q`, `module`, `minHz`, `maxHz`, `sort` (`capturedUtc`, `frequencyHz`, `moduleName`, `mode`, `distanceKm`, `snrDb`), `dir`, `page`, `pageSize` (max 100) |
| `POST /api/rf/logs`, `DELETE /logs/{id}` | Manual entry (`?homeGrid=` optional) |
| `POST /api/rf/logs/import?homeGrid=` | CSV or JSON, body or multipart (5 MB). CSV columns: `capturedUtc,moduleName,frequencyHz,mode,gridLocator,snrDb,callsignOrId,notes` (the first four are required). Returns `{ imported, skipped, errors: [{ row, message }] }` |
| `GET/POST /api/rf/bookmarks`, `DELETE /bookmarks/{id}` | Station bookmarks |

### Database migrations

The schema is managed by EF Core migrations in `Persistence/Migrations`, and the local `dotnet-ef` tool is pinned in `dotnet-tools.json`. On startup, a database created by an earlier build (before migrations existed) is baselined automatically, then upgraded in place.

```bash
dotnet tool restore
dotnet ef migrations add <Name> -p src/Hubertech.Pulse.Api -o Persistence/Migrations
```

## Adding a module

Implement the contracts in `Modules/ModuleContracts.cs` and register them. The shell needs no changes.

```csharp
builder.Services.AddScoped<IDashboardModuleSummaryProvider, RecipesSummaryProvider>();
builder.Services.AddScoped<ISearchProvider, RecipesSearchProvider>();
```

A provider that throws is isolated: its tile is shown with an `error` status, and its search hits are skipped. Mutating endpoints should opt into rate limiting with `.RequireRateLimiting(RateLimitPolicies.WriteEndpoints)`.

Any server-side fetch of a user-supplied URL must go through `SafeUrlValidator`. Validate the URL with `ValidateAsync`, then send the request with the named client `SafeUrlValidator.HttpClientName`. Its connect callback re-checks the dialled IP on every connection, which blocks DNS rebinding and redirects to private addresses.

## Configuration (`src/Hubertech.Pulse.Api/appsettings.json`)

| Key | Default | Meaning |
| --- | --- | --- |
| `Urls` | `http://127.0.0.1:5180` | Listen address (loopback only). Override with `--urls` (what the launcher's `-Port` does) or the unprefixed `URLS` variable. `ASPNETCORE_URLS` does **not** override it, because `appsettings.json` loads after `ASPNETCORE_`-prefixed variables. |
| `ConnectionStrings:DefaultConnection` | `""` | Empty = `%LOCALAPPDATA%\Hubertech.Pulse\hubertech_pulse.db`. An explicit value is used as-is; a relative path is anchored to the content root. |
| `AllowedOrigins` | `[]` | CORS origins (Development adds the local Angular dev server). Same-origin hosting and the dev proxy need none. |
| `RateLimiting:WriteEndpoints` | `30` per `60` s | `PermitLimit`, `WindowSeconds` and `QueueLimit` of the `write-endpoints` policy, per client IP. |
| `AutoDiscovery:Enabled` | `true` | Kill switch for all automatic background network work (Autodesk catch-up sync and source discovery, recipe discovery and re-crawls, feed recovery, RF registry sync and receiver probes). `false` = nothing is fetched unless you click Sync, Crawl now, Refresh or a Discover button. |
| `AutoDiscovery:StartupDelaySeconds` | `2` | Wait before the first background pass, so startup and the first page load stay fast. |
| `AutoDiscovery:DormancyDays` | `180` (not in the file) | An Active feed whose newest post is older than this becomes Stale. |
| `AutoDiscovery:RequestTimeoutSeconds`, `MaxResponseBytes`, `UserAgent` | `15`, 5 MB, `HubertechPulse/1.0 (…)` (not in the file) | Defaults for `ResilientHttpFetcher`. Autodesk feeds always use 15 s and 5 MB. |
| `AutodeskPulse:EnableBackgroundSync` | `true` (not in the file) | `false` turns only the Autodesk background loop off. |
| `AutodeskPulse:StartupDelaySeconds`, `DeepRecipes:StartupDelaySeconds` | unset (not in the file) | Per-module override of `AutoDiscovery:StartupDelaySeconds`. |
| `AutodeskPulse:SeedFeeds` | `[]` | Feeds (`Name`, `FeedUrl`, `Kind`, `DefaultProductsCsv`, `DefaultTagsCsv`) added on startup if missing. Each URL must pass `SafeUrlValidator`. |
| `AutodeskPulse:SeedBuiltInSources` | `true` | Add the 8 built-in starter sources once each. |
| `AutodeskPulse:AutoDiscoverOnStartup`, `DiscoveryIntervalHours` | `true`, `6` | Run discovery automatically (when due at startup, then on this interval). `false` = only **Discover now**. |
| `AutodeskPulse:StackExchange` | `Enabled: true`, `ApiKey: ""`, 8 tags | Stack Overflow questions. Set the key with the `AutodeskPulse__StackExchange__ApiKey` environment variable, not in the file. Also has `Site`, `PageSize` (30) and `MinQuotaRemaining` (20). |
| `AutodeskPulse:GitHub` | `Enabled: true`, `Token: ""`, 4 queries | Repository search for releases.atom candidates. Set the token with `AutodeskPulse__GitHub__Token`. Also has `PerPage` (20), `MaxCandidatesPerRun` (20) and the delays (7 s without a token, never lower; 2 s with one). |
| `AutodeskPulse:BlogrollDiscovery` | `Enabled: true`, `MaxCandidatesPerRun: 15`, `MinKeywordMatches: 2` | Discovery from links in articles; `MaxArticlesPerRun` (10) caps the pages fetched. |
| `AutodeskPulse:SyncIntervalMinutes` | `30` | A feed counts as stale once it is this old. Stale feeds are synced at startup, then on this timer while the app is open. |
| `AutodeskPulse:Versions` | `2023`–`2027` | Version tags recognised in posts. |
| `AutodeskPulse:ProductKeywords` | Revit, AutoCAD, Civil 3D, APS | Product → keywords, matched as whole words. |
| `AutodeskPulse:TopicKeywords` | API terms | Topic tags such as `FilteredElementCollector` or `Transaction`. |
| `DeepRecipes:SeedBuiltInSources` | `true` | Add the 3 built-in starter sources once each. |
| `DeepRecipes:SeedSources` | `[]` | Seeds (`Name`, `Url`, `Kind`, `MaxPagesPerCrawl`) added on startup if missing. Each URL must pass `SafeUrlValidator`. |
| `DeepRecipes:CrawlIntervalHours` | `6` | Active feed/sitemap sources older than this are re-checked (with URL healing) and re-crawled while the app is open. `0` = only on **Crawl now**. |
| `DeepRecipes:AutoDiscoverOnStartup`, `DiscoveryIntervalHours` | `true`, `6` | Run web discovery automatically (on launch when due, then on this interval). Needs `AutoDiscovery:Enabled`. |
| `DeepRecipes:Discovery` | see file | Marginalia: `BaseUrl` (`https://api2.marginalia-search.com`; HTTPS only, the retired `api.marginalia.nu` hosts are refused), `ApiKey` (`public`; set your own with `DeepRecipes__Discovery__ApiKey`), `DefaultCount` 20 (1–100), `TimeoutMs` 150 (50–250), `MaxPerDomain` 2 (1–100), `MaxPagesInspectedPerRun` 25, `MinAntiSeoScoreToAdmit` 45, 8 `StarterQueries`, and the keyless fallback `WibyFallbackEnabled` (`true`) with `WibyBaseUrl` (`https://wiby.me`, HTTPS only). |
| `DeepRecipes:LinkGraph` | `Enabled: true`, `MaxNewDomainsPerRun: 10` | Queue sites linked from very clean pages (`MinSourceScore` 65, not in the file) as candidates. |
| `DeepRecipes:RankingWeights` | see file | Points for completeness, structured data, text ratio and obscurity, and penalties for scripts, trackers, external links and preamble. |
| `RfBench:HomeGrid` | `""` | Optional default home Maidenhead locator (4 or 6 characters). An invalid value is ignored. |
| `RfBench:AutoDiscoverOnStartup` | `true` | Sync the receiver registry and probe receivers in the background (also needs `AutoDiscovery:Enabled`). |
| `RfBench:RegistryUrls` / `FallbackRegistryUrl` | sdr-list.xyz | Receiver registries, tried in order. |
| `RfBench:RegistrySyncMinutes` / `ProbeIntervalSeconds` / `ProbeConcurrency` / `ProbeTimeoutSeconds` / `StalePruneDays` | 5 / 60 / 20 / 4 / 7 | Sync and probe schedule, clamped to safe ranges. |
| `RfBench:MapStyleUrl` | `""` | Optional MapLibre style URL; blank = offline SVG map, no tile requests. |
| `RfBench:Streaming` | `Enabled: true`, `MaxConcurrentSessions: 1`, `IdleTimeoutSeconds: 300`, `ConnectTimeoutSeconds: 10` | Spectrum View live tuning relay. Sessions are clamped to 1–2, idle time to 10–3600 s, connect time to 2–60 s. `Enabled: false` hides Tune Live. |

A leftover `src/Hubertech.Pulse.Api/data/hubertech_pulse.db` from early builds triggers a single startup warning. It is never copied or deleted.

## Operational notes

- **Local only:** the API listens on loopback (`127.0.0.1:5180`). There is no cloud host, domain, reverse proxy or Docker image.
- **Intermittent use:** the app is expected to be closed most of the time.
  - On each start, **Autodesk Pulse** catches up enabled feeds that have gone stale.
  - RSS/Atom feeds only list a rolling window of recent posts, so entries that drop out of a feed while the app is closed cannot be recovered later.
  - Receiver uptime only counts while the app is open.
- **Deep Recipes** searches Marginalia and reads the recipe pages it returns, the sites those pages link to, and the feeds, sitemaps and pages you add. It honours `robots.txt` everywhere and spaces requests to the same site 2 s apart.
- **RF Bench** syncs the sdr-list.xyz registry and probes each receiver's web page (headers only). It does not scrape KiwiSDR listing pages. Clicking a receiver opens its own web interface in a new tab, pre-tuned to your frequency and mode when its software supports that. The one exception to "no proxying" is **Tune Live** for UberSDR stations: the loopback-only relay streams spectrum and audio for the receiver you picked, holds one listener slot, and stores nothing. The V3 Bench & Logs tab is fully offline, and bookmark URLs are validated on save, never fetched.
- **Hands-off maintenance:** Autodesk feeds back off when they fail, follow permanent moves, find relocated feeds on their own site and retire themselves after two weeks in quarantine, so a feed list left alone for months stays clean. Set `AutoDiscovery:Enabled` to `false` for a session with no automatic network traffic at all; manual actions still work.
- **Cold start makes requests by design:** with the shipped defaults, a launch catches up Autodesk sources, runs Autodesk and recipe discovery when due, and syncs and probes the RF receiver registry. Set `AutoDiscovery:Enabled` to `false` and a launch makes no outbound HTTP requests at all; the integration tests check this.
- **URL safety:** every server-side fetch of a user-supplied URL goes through `SafeUrlValidator`. It rejects non-HTTP(S) schemes, credentials and loopback/private/link-local addresses, and re-checks the resolved IP on every connection, which also covers redirects and DNS rebinding.
