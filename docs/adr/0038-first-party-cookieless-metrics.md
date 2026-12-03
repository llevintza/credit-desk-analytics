# ADR-0038: First-party cookieless usage metrics: an own `/api/ui-events` relay into OpenTelemetry counters and Grafana dashboards; GA4 and Umami retired after a 14-day parity window

- **Status:** Proposed
- **Date:** 2026-11-16
- **Phase / PR:** epic #691, story #698 (this ADR, docs only). The implementation is a later PR of #698 and starts after #696 (ADR-0037, backend OpenTelemetry) merges. Supersedes the client analytics part of [ADR-0034](0034-analytics-and-access-monitoring.md) (Decision 8 below).

## Context

Leo wants budget-friendly usage metrics on dashboards of his own, kept as invisible to the visitor as the law allows (epic #691, preference 4). What runs today (ADR-0034, epic #645) misses most visitors:

- **GA4** sends nothing until a signed-in visitor clicks **Allow** on the consent banner (ADR-0034 §2, D3). Signed-out visitors are never counted, and the banner is friction.
- **Umami Cloud Hobby** allows one website, which the account's blog already uses (ADR-0034 D5), so the app shares its 100K events a month and its dashboard, tagged `cda`. Custom metrics are limited to named events.
- **#690:** the SPA's own sender switches both off when the browser sends Do Not Track or Global Privacy Control (`analytics.model.ts`). Brave sends GPC by default. Filter lists can also drop the browser's `POST https://gateway.umami.is/api/send`. Those visitors are invisible, and so is the size of the gap.
- **#689:** Brave Shields blocks the login page's cross-site `GET https://<Render host>/health` from the Pages origin (`(blocked:other)`). A parallel PR moves the SPA's probe to `GET /api/health`, which Brave lets through (`/api/access-requests` from the same page isn't blocked).

The facts this ADR builds on:

- **Two origins serve the same SPA** (README §4, ADR-0024). Production visitors load it from GitHub Pages at `https://llevintza.github.io/credit-desk-analytics/` and it calls the API on the Render host, `https://credit-desk-analytics.onrender.com`. Both `github.io` and `onrender.com` are on the Public Suffix List, so the two are **different sites**, not just different origins: every API call is a third-party request to Brave Shields and to filter lists' `$third-party` rules. The Render service also serves the same SPA from its own `wwwroot` (`Program.cs`: `UseDefaultFiles`, `UseStaticFiles`, `MapFallbackToFile("index.html")`).
- **Auth uses no cookies.** The API takes bearer tokens in `Authorization`; the refresh token sits in the tab's `sessionStorage` (ADR-0024). CORS allows the exact origins in `CORS_ALLOWED_ORIGINS`, without credentials (`CorsSetup.cs`). So no auth cookie and no `SameSite` attribute exist today to break.
- **The Pages origin is shared** with every Pages site of the account, including the blog, which loads Umami's hosted script on that origin (ADR-0034 §3a). Only an origin of the app's own ends that.
- **Render free tier:** the instance spins down after 15 idle minutes and takes about a minute to come back (README §4: 30–60 s; Render: "about one minute").
- **Backend telemetry is #696 (ADR-0037, written in parallel, not merged).** Its expected decision is Grafana Cloud Free over OTLP push, with the OTel .NET SDK exporting straight from the API and nothing to host. This ADR rides on that pipeline and adds no exporter of its own. If ADR-0037 picks another OTLP backend, Decisions 1–5 still hold and only the dashboards' home (Decision 6) moves. **Dependency (A-703-2):** this ADR's implementation doesn't start until ADR-0037 is merged. That PR re-confirms against the merged ADR-0037 the backend, the free-tier series limit, the `target_info` handling of resource attributes and the meter name (`Levisoft.CreditDesk`, which also depends on ADR-0036 and the #693 rename), and amends this ADR where they differ.
- **Rate limits:** every `/api` request passes a per-caller token bucket (60 a minute, burst 60; README §7.2), a per-user concurrency limiter for signed-in callers, and a shared database limiter that endpoints marked `NoDatabaseEndpoint` skip (`RateLimiting.cs`; the GA relay already uses that route).
- **Free tiers and no pingers** (README §7.2): nothing may add a timer that wakes Render or Neon.

## Options considered

1. **A. First-party relay → OpenTelemetry → Grafana Cloud.** The SPA posts whitelisted `{event, route}` pairs to our own API. The API counts them in an OTel counter and logs one structured line per visitor and day; both go out through #696's OTLP exporter. Dashboards are JSON in this repo.
2. **B. PostHog Cloud, free tier, cookieless mode.** The PostHog web SDK in the SPA (or our own sender to its capture API), with `cookieless_mode` and a reverse proxy through the API to dodge filter lists.
3. **C. Self-hosted Umami on Neon.** Umami (MIT) as a second Render free service with its own Neon project. Already rejected once as ADR-0034 U3.
4. **D. Cloudflare Web Analytics.** Its JS beacon on both copies of the SPA.
5. **E. Self-hosted Prometheus and Grafana** (pull, or a push gateway), on a host of our own.
6. **F. Keep GA4 and Umami** as they are (ADR-0034).

## Evaluation

### Free-tier numbers (read 2026-11-16)

Each number below comes from the vendor's own domain on 2026-11-16. `grafana.com`, `render.com`, `docs.github.com`, `porkbun.com`, `netlify.com` and `vercel.com` didn't resolve from the worker's machine for a direct fetch that day, and `developers.cloudflare.com`, `pricing.registrar.cloudflare.com` and `namecheap.com` refused it, so those figures are from the vendor's own pages as returned by a web search restricted to that vendor's domain. They are marked †, and every row that holds one carries a †. The implementation PR re-reads the marked pages before it relies on a figure.

| Vendor | What the free tier gives | Source |
|---|---|---|
| Grafana Cloud Free | 10k active metric series a month with 14 days' retention; 50 GB logs and 50 GB traces a month, 14 days' retention; Frontend Observability 50k sessions a month (an older get-started page says 250k; the pricing and product pages say 50k). OTLP ingestion is the route ADR-0037 evaluates. | † https://grafana.com/pricing/, https://grafana.com/products/cloud/metrics/, https://grafana.com/docs/grafana-cloud/platform/pricing-and-usage/logs/, https://grafana.com/products/cloud/frontend-observability/ |
| PostHog Cloud | 1M product-analytics events a month free; on the free plan, events past the limit are "permanently dropped" and you can't be charged by surprise; 1 year's retention on free plans. Cookieless mode must also be switched on in the project settings; users who decline are counted with "a privacy-preserving hash calculated on PostHog's servers". | https://posthog.com/pricing, https://posthog.com/product-analytics/pricing, https://posthog.com/tutorials/cookieless-tracking, https://posthog.com/docs/privacy/data-collection |
| Umami Cloud Hobby | $0; 1 website; "up to 100K events per month"; 6 months' retention; no team members; Hobby has no "additional events", so its over-limit behaviour isn't stated. Self-hosted: MIT, Node.js 20.19+ (22 LTS recommended), PostgreSQL 12.14+ only. Visitors are a hash of website id, IP, User-Agent and a salt that "rotates monthly by default". | https://umami.is/pricing, https://docs.umami.is/docs/install, https://docs.umami.is/docs/faq, https://docs.umami.is/docs/metric-definitions |
| Cloudflare Web Analytics | Free, "available on all plans"; custom events "not yet"; no query strings or UTM; unsampled data kept 7 days, then aggregated to ~10% of the volume, 6 months visible; soft limit of 10 sites per account; a JS beacon from `static.cloudflareinsights.com` (or `/cdn-cgi/rum` on a proxied zone). | https://developers.cloudflare.com/web-analytics/faq/, https://developers.cloudflare.com/web-analytics/about/ |
| Render free web service | Spins down after 15 minutes without inbound traffic; about a minute to wake; 750 free instance hours a month per workspace; free services in a Hobby workspace get custom domains with automatic TLS (two included). | † https://render.com/docs/free, https://render.com/docs/custom-domains (via render.com search) |
| GitHub Pages custom domain | Free on GitHub's side; a subdomain is a `CNAME` to `<user>.github.io`; Let's Encrypt certificate and "Enforce HTTPS". | † https://docs.github.com/en/pages/configuring-a-custom-domain-for-your-github-pages-site/about-custom-domains-and-github-pages, https://docs.github.com/en/pages/getting-started-with-github-pages/securing-your-github-pages-site-with-https |
| A domain (option (a)) | Cloudflare Registrar sells at cost ("at or below what registries and ICANN charge us"); its price table lists **$11.17** a year for `.com`, the same for registration and renewal. Porkbun lists `.com` at **$11.81** a year. Cheap first years renew high: `.xyz` from **$1.29–$2.00** for the first year renews at **$13.61–$21.48**; `.click` **$1.80** renews at **$17.98** (Porkbun and Namecheap pages as returned by search, snapshots of uneven age: check at purchase). | https://www.cloudflare.com/products/registrar/, † https://pricing.registrar.cloudflare.com/, † https://porkbun.com/products/domains, † https://www.namecheap.com/domains/ |
| Cloudflare Pages + Pages Functions (option (d1)) | Requests to static assets "are free and unlimited". Functions requests count against the Workers Free plan's **100,000 requests a day** (reset at midnight UTC); past it, Error 1027, and the project chooses to fail open (static still served) or closed. Once a project has Functions every request invokes them unless `_routes.json` limits them to `/api/*`. `_redirects` can't proxy to an external domain ("relative URLs" only), so the proxy must be a Function. A Worker's **cross-zone** subrequest reaches a Cloudflare-fronted origin with `CF-Connecting-IP` set to the fixed Worker address `2a06:98c0:3600::103`, not the visitor's. | † https://developers.cloudflare.com/pages/functions/pricing/, https://developers.cloudflare.com/workers/platform/limits/, https://developers.cloudflare.com/pages/configuration/redirects/, https://developers.cloudflare.com/fundamentals/reference/http-headers/ |
| Netlify Free (option (d2)) | **300 credits a month**, hard limit, no auto-recharge; bandwidth costs 20 credits per GB (≈ **15 GB a month**); when credits run out "projects pause until the next billing cycle". A `200` redirect rule is a rewrite and can proxy to an external URL; proxied requests **time out after 26 seconds**. | † https://docs.netlify.com/manage/accounts-and-billing/billing/billing-for-credit-based-plans/credit-based-pricing-plans/, https://www.netlify.com/pricing/, https://docs.netlify.com/manage/routing/redirects/rewrites-proxies/ |
| Vercel Hobby (option (d3)) | 100 GB Fast Data Transfer, 1,000,000 Edge Requests, 10 GB Fast Origin Transfer a month; Hobby is paused when it exceeds the included usage. The terms limit Hobby to "personal or non-commercial use". | † https://vercel.com/docs/plans/hobby, https://vercel.com/legal/terms, https://vercel.com/docs/limits/fair-use-guidelines |
| Public Suffix List | `pages.dev`, `workers.dev`, `netlify.app`, `vercel.app`, `github.io` and `onrender.com` are each a private-section entry, so `<project>.pages.dev` (and the others) is a **site of its own**, not one shared with other projects on the host. | https://publicsuffix.org/list/public_suffix_list.dat (`VERSION: 2026-11-15_20-28-43_UTC`) |

### Options compared

| Option | Cost | Consent banner | Ad-block / Brave loss | Custom events | Multi-site | What it adds to run |
|---|---|---|---|---|---|---|
| **A. Own relay → OTel → Grafana** | $0 (inside Grafana Free; plus ~$11.17/yr if Decision 3 picks a domain) | **No:** no cookie, no storage, no identifier leaves the server, aggregate counts | **Lowest:** a path on our own API that no generic filter rule matches (below); none at all for `$third-party` rules once same-site | **Any** (a whitelist in our code) | Yes: a `service` label, per site | One endpoint and one counter in the API; dashboard JSON |
| B. PostHog cookieless | $0 up to 1M events/month, then dropped | Not in cookieless mode | High on PostHog's own host; low only with a reverse proxy through our API, which is then A's endpoint plus a vendor | Yes | Yes (projects) | A vendor SDK (or sender), a proxy, a project setting, a second dashboard tool next to Grafana |
| C. Self-hosted Umami | $0 licence; a second Render service shares the 750 hours | No | Medium (our own host, but Umami's well-known script and paths are listed) | Yes (event data) | Unlimited | A second service to patch; it sleeps after 15 minutes, so the first hits after idle are lost or wait a minute; every page view wakes a second Neon compute. Rejected in ADR-0034 U3 for the same reasons. |
| D. Cloudflare Web Analytics | $0 | No | Medium: the beacon host is a common list entry; only a Cloudflare-proxied zone avoids it, and we have none | **No** custom events | 10 sites (soft) | A third-party **script** on the shared Pages origin, which ADR-0024 and the #355 check forbid |
| E. Self-hosted Prometheus + Grafana | Host cost: nothing free is always on | No | Same as A | Yes | Yes | An always-on host; Render free sleeps, so a pull scraper or push gateway there loses data |
| F. Keep GA4 + Umami | $0 | **GA4: yes** | High (GPC/DNT switch both off by design; the Umami gateway is listed) | Limited | Umami: 1 site, shared with the blog | Nothing new; the gaps in Context stay |

A is the only option that counts signed-out visitors and GPC/DNT visitors, keeps every byte on our own host, needs no banner and no new service, and puts the numbers on the same dashboards as #696's backend telemetry. B is the runner-up: it is a capable product, but at our volume it adds a vendor and a second dashboard for nothing A lacks, and it needs the same proxy endpoint A builds anyway.

### Which path the beacon posts to

The path has to survive filter lists. The EasyPrivacy general list (`easyprivacy/easyprivacy_general.txt`, `master`, read 2026-11-16 from https://raw.githubusercontent.com/easylist/easylist/master/easyprivacy/easyprivacy_general.txt) was checked rule by rule against each candidate:

| Candidate | Matching rule | Verdict |
|---|---|---|
| `/api/collect` | `/api/collect\|$ping,xmlhttprequest` | **blocked** (beacons are `ping`) |
| `/api/track` | `/api/track?guid`, `/track?event=` with those queries | risky |
| `/api/t` | none, but `/api/t/c\|` and `/api/t/gtm/*` sit next to it | works today; a one-letter path next to listed ones is the likeliest to be caught by the next generic rule |
| `/api/beacon`, `/api/metrics`, `/api/telemetry`, `/api/events`, `/api/e`, `/api/usage` | none | works today |
| `/api/ui-events` | none | works today |
| `/api/analytics/ga` (today's GA relay) | none (`/analytics/ga.js` needs `.js`) | works today |
| `/health`, `/api/health` | none in EasyPrivacy | `/health` is blocked by Brave anyway (#689, likely another list) |

**Chosen: `POST /api/ui-events`.** No rule matches it, it names what it carries, and it stays clear of words filter authors target (`track`, `collect`, `beacon`, `telemetry`, `analytics`, `metrics`) and of `/api/admin/usage`, the admin Usage page's endpoint. It sits under `/api`, next to `/api/health` (#689), so it is covered by the same CORS, CSP `connect-src` and rate limiting as the rest of the API, with no new host. The implementation PR re-runs this check against the list of the day.

### Series budget (Grafana Free: 10k active series)

`levisoft_ui_events_total{service, event, route}` is one series per label combination that has had a sample recently. Every label is a closed set, enforced on the server:

| Label | Values | Count |
|---|---|---|
| `service` | `levisoft.creditdesk.web` today; one more per Levisoft site that later posts to a relay | 1 (budget 3) |
| `event` | `page_view`, `login`, `logout`, `request_demo`, `export_csv`, `preset_saved`, `preset_applied`, `grid_query`, `lab_switch`, `privacy_view`, `web_vital_poor`, plus `other` for a known client sending a name the server doesn't know | 12 |
| `route` | the router's patterns: `login`, `privacy`, `positions`, `funds`, `insights`, `deals`, `lab`, `usage`, `admin/access-monitor`, `admin/access-requests`, plus `other` for anything else (the `**` redirect) | 11 (budget 15) |

- **Worst case, every combination:** 3 × 12 × 15 = **540 series, 5.4% of 10k**. Today's real ceiling: 1 × 12 × 11 = 132, and most pairs never occur (`login` only fires on the `login` route), so the expected count is under 60.
- **Two support counters:** `levisoft_ui_events_rejected_total{service, reason}` with `reason` ∈ {`unknown_event`, `unknown_route`, `bad_origin`, `too_large`, `bot`, `rate_limited`, `global_cap`, `visitor_cap`}: ≤ 3 × 8 = 24 series. `levisoft_ui_visitors_total{service}` (Decision 4): ≤ 3.
- **Resource attributes don't multiply this.** ADR-0037 sets the resource (`service.name=levisoft.creditdesk.api`, `service.version`, `deployment.environment`). Grafana Cloud keeps resource attributes on a separate `target_info` series and promotes only `job` and `instance` to labels, so each restart of the free instance (a new `service.instance.id`) starts a new set of these series while the old set ages out of the active window. Worst case at, say, 4 restarts inside one active window: 4 × 567 = 2,268, still 23% of 10k. ADR-0037 owns the backend's own series budget; this ADR's share is **≤ 567 steady, ≤ 2,268 during restart churn**.
- **What can't happen:** a label value from the client that isn't in the server's sets. An unknown event becomes `other` (and is counted in `rejected_total{reason="unknown_event"}`), an unknown route becomes `other`. No id, no query string, no user, portfolio, email or free text can reach a label.

### Log volume for unique visitors (Grafana Free: 50 GB/month)

One structured log line per visitor per salt day (Decision 4), ~300 bytes with the OTel envelope. ADR-0034 §2 estimated ~100 sessions a day; even at 1,000 distinct visitors a day that is 30,000 lines ≈ **9 MB a month, 0.02% of 50 GB**.

### Bytes on the visitor's side

A batch is `{"s":"web","e":[["page_view","positions"],…]}`: ~25 bytes per event, ≤ 20 events, under 600 bytes per beacon, one beacon per page hide or per 20 events. The sender is a few dozen lines replacing today's Umami and GA senders, so the initial bundle shrinks rather than grows; the implementation PR measures it with `perf/bundle-budget.mjs` against main (README §10: < 500 KB Brotli).

## Decision

### 1. The event whitelist (client and server)

- One closed list of event names in the web app (`core/analytics/`), mirrored by a closed list in the API: `page_view`, `login`, `logout`, `request_demo`, `export_csv`, `preset_saved`, `preset_applied`, `grid_query`, `lab_switch`, `privacy_view`, `web_vital_poor`. Adding a name is a code change in both places with a test, and a re-check of the series budget above.
- The route is the router's **pattern** (`deals`, never `/deals/42`, never a query string, which can carry grid filters). The server maps it through its own closed list; anything else is `other`.
- `page_view` fires when the route pattern changes, never on grid scrolling, sorting or filtering (the rule ADR-0034 §2 already set for Umami). `grid_query` counts a **new** grid query (the user changed a filter, sort or grouping), by route only, with no mode, column or value; the infinite row model's block fetches while scrolling are not events.
- **Nothing else is sent:** no cookie, no `localStorage` or `sessionStorage` key, no user id, no pseudonymous key (ADR-0034's `analyticsKey` isn't attached), no portfolio, no referrer, no screen size, no title, no language. Signed-out visitors are counted the same way as signed-in ones; the beacon carries no `Authorization` header.

### 2. The client sends: `navigator.sendBeacon` batches to `POST /api/ui-events`

- Events queue in memory (per tab, gone on close). The queue is flushed with `navigator.sendBeacon` on `visibilitychange` to `hidden` and on `pagehide`, and early when it reaches 20 events. If `sendBeacon` returns `false` (or is missing), one `fetch(…, { method: 'POST', keepalive: true })` is tried, then the batch is dropped: never retried, never stored.
- The body is JSON sent as **`text/plain;charset=UTF-8`**, a CORS-safelisted type: a cross-origin `sendBeacon` with `application/json` would need a CORS preflight, which beacons don't reliably get (Chrome has refused such beacons outright), so the server parses `text/plain`. The response is ignored by design.
- The API base is the same one the SPA already uses for every call, so the beacon goes to the same host as `/api/health` and the rest of the API. No new host, no CSP change: `connect-src` already allows it on both copies.
- **No beacon wakes the server on its own (A-703-6).** The queue is held until the SPA's `/api/health` probe (#689, #702) has answered `ready`; a tab hidden before that drops its queue. The login page's probe already wakes a sleeping instance on every visit, so a beacon adds no wake of its own, and none sits in a request the waking instance holds for a minute and then loses.
- Local, compose, CI and e2e runs send to their own local API, where the counters go nowhere unless an OTLP endpoint is set (ADR-0037: telemetry is off when it is unset).

### 3. Same-site delivery

#698 point 3 asks for (a) a custom domain (`app.<domain>` on Pages, `api.<domain>` on Render), (b) the SPA from the API's `wwwroot` only (the Render host canonical; Pages retired or reduced to a redirect), and (c) staying cross-site. Leo added (d), a free static host that proxies the API under one origin, on 2026-11-16. The side-by-side table follows (d).

#### Option (d): a free static host that proxies `/api/*` to Render under one origin (added at Leo's request, 2026-11-16)

The SPA moves to a free static host on a hostname of its own, and that host forwards `/api/*` to the Render service, so the browser sees **one origin** for the page and the API. Three hosts were checked (figures in the free-tier table above):

| | (d1) Cloudflare Pages + a Pages Function | (d2) Netlify, a `200` rewrite rule | (d3) Vercel Hobby, an external rewrite |
|---|---|---|---|
| Proxy | A ~30-line Function on `/api/*` (`_routes.json` keeps static files off it); `_redirects` can't proxy to another domain | Config only | Config only (not re-read today) |
| Own site? (PSL) | yes, `pages.dev` | yes, `netlify.app` | yes, `vercel.app` |
| Free-tier ceiling | Static unlimited; **100k Function requests a day**, i.e. every API call. Estimate: ~100 sessions × ~150 calls ≈ 15k a day, ~6× headroom. Past it: Error 1027 on `/api` until midnight UTC (static still served if set to fail open) | 300 credits a month ≈ 15 GB; the site **pauses** until next month when they run out | 1M edge requests, 100 GB; **paused** when exceeded |
| Timeouts vs Render's ~1-minute wake and the mark stream (SSE, minutes) | No wall-clock cap documented for a Function waiting on its subrequest (not re-read today; checked before building) | **26 s**: the first calls during a wake fail, and a long-lived mark stream is cut | not re-read |
| Visitor's address at the API | **Lost:** Render sits behind Cloudflare, so the Function's subrequest is cross-zone and arrives with `CF-Connecting-IP` = Cloudflare's fixed Worker address for **every** visitor | Netlify's egress address; whether the client address is forwarded wasn't readable today | not re-read |
| Terms | fine | fine | "personal or non-commercial use" only, a risk for a Levisoft-branded demo |

**(d2) and (d3) are out:** (d2) cuts the mark stream and every call during a wake at 26 s, and pauses the whole site when credits run out; (d3)'s terms don't fit and it also pauses. **(d1) is the $0 contender**, with one hard requirement: **the visitor's address must survive the proxy.** If every visitor reaches the API as one address, then the login window (5 a minute per address) becomes a global lockout one script can trigger; this ADR's per-caller event budget and visitor hash collapse; and ADR-0034's sign-in address keys and H2/H3 heuristics see one address. So (d1) needs the Function to pass the visitor's `CF-Connecting-IP` in a header the API trusts **only** when it carries a shared secret (an HMAC of address and timestamp under a key set in both the Cloudflare and Render dashboards), plus a change to `ClientAddress` (ADR-0005, #116) with its own tests. That is new security-sensitive code on every request's path, and a secret in two dashboards.

Other (d1) consequences: no CORS (same origin); cookies would be first-party and host-only on `<project>.pages.dev` (the Function passes `Set-Cookie` and `Authorization` through unchanged); the CSP becomes a real header from a `_headers` file (so `frame-ancestors` and HSTS work, which the Pages meta CSP can't do); the login page still paints at once from the static host while Render wakes; a flood of `/api` requests can spend the 100k daily quota and take the API offline until midnight UTC, and the free tier offers no zone-level rate limiting for a `pages.dev` host to stop it. One more vendor account for Leo. Filter lists: the calls are first-party; whole-suffix blocks of `pages.dev` were not found in EasyPrivacy, and a block of our own host would only follow abuse of it.

#### The options side by side

| | (a) Custom domain | (b) `wwwroot` only | (c) Stay cross-site | (d1) Cloudflare Pages + Function |
|---|---|---|---|---|
| Money | **$11.17 a year** (`.com` at cost, Cloudflare Registrar, first year = renewal; Porkbun $11.81). Cheaper first years (`.xyz` $1.29–2.00, `.click` $1.80) renew at $13.61–21.48, so `.com` at cost is cheapest from year 2. Custom domains and TLS are free on both free tiers: GitHub Pages charges nothing for one, and Render's Hobby workspace includes two with automatic certificates | $0 | $0 | $0 |
| Same-site? | **Yes** (`app.` and `api.` share `<domain>`). Still cross-**origin**, so CORS stays, with `https://app.<domain>` as the allowed origin | **Yes, same origin**; CORS unused | No | **Yes, same origin**; CORS unused |
| Brave Shields and filter lists | `$third-party` rules and Shields' third-party blocking no longer apply to API calls; only generic path rules do, which the path choice avoids. Fixes #689's class of block for good, and lets #697's RUM relay through `api.` | Same as (a) | Every call stays third-party. `/api/ui-events` and `/api/health` match no list today and `/api/…` calls get through Brave now, so the loss is probably small but **unmeasured** and can grow with any new third-party rule | Same as (b) |
| The shared Pages origin (ADR-0034 §3a, ADR-0024) | **Ended:** the app gets an origin of its own | **Ended** | Stays | **Ended** |
| CSP | API `AppCsp` unchanged; the Pages meta CSP's `connect-src` names `https://api.<domain>` instead of the Render host (`pages.yml`, `[workflows]`) | `connect-src 'self'` only | Unchanged | `connect-src 'self'`, as a real header from `_headers` |
| Cookies / `SameSite` / auth | No change needed: bearer tokens, no cookie. **Opens** ADR-0024 option 1 later: an `HttpOnly; Secure; SameSite=Lax` refresh cookie with `Domain=<domain>` (a separate ADR-0024 revision) | No change needed; a host-only `__Host-` refresh cookie becomes possible later | No change; a cookie would be third-party, partitioned or dropped by Safari and Firefox (ADR-0024 option 2) | No change needed; a host-only first-party cookie becomes possible later |
| Visitor's address at the API | Unchanged | Unchanged | Unchanged | **Needs the signed forwarding header** above, or rate limits and sign-in telemetry break |
| Cold start | Unchanged: Pages paints the login page at once while the API wakes | **Worse:** ~1 minute on Render's loading page before anything of ours paints | Unchanged | Unchanged (static from the edge; the API wakes behind the proxy) |
| Work for Leo | Buy the domain; two DNS records; Pages and Render custom domains; `CORS_ALLOWED_ORIGINS`, `APP_URL` | Retire Pages; canonical and Search Console move | None | A Cloudflare account and Pages project; the forwarding secret in two dashboards; retire GitHub Pages; canonical and Search Console move |
| Work in the repo | A `[workflows]` PR: `pages.yml` `--base-href /`, meta CSP host. App: canonical link and Search Console (#683, #684); `perf/security-headers.mjs`. GitHub redirects old `github.io` links to the custom domain (checked on the day) | A `[workflows]` PR retiring or reducing `pages.yml`; README §4 and ADR-0024 revised | None | The Function; the `ClientAddress` trust change and tests; a deploy route (Git integration, or a `[workflows]` job with a Cloudflare token in `production`); `_headers`; README §4 and ADR-0024 revised |
| Risk | A lapsed renewal takes the app down; a registrar account | Every cold visit waits a minute; static files count against Render's free bandwidth | The undercount stays invisible; the §3a exposure stays | A proxy on every API call; a flood can spend the daily quota; new trust code for the client address |

**`/api/health` under every option (A-703-3):** it stays the SPA's probe in all four. Under (a), (b) and (d1) the third-party rules no longer apply, but generic path rules still could match `/health` (#689's cause was never pinned to one list), so `/api/health` and #702's `blocked` state stay as defence in depth, and one probe path is simpler for the SPA than one per hosting option. `/health` stays for Render's health check and the deploy smoke test (README §7.2, §14.2). The two paths are kept on purpose, for those two callers.

**Recommendation: (a), a custom domain.** For $11.17 a year it fixes three things at once, with no code in the request path: Brave's and the lists' third-party rules stop applying to the API (this ADR's beacon, #689's probe, #697's RUM), the app leaves the shared Pages origin (ADR-0034 §3a), and an `HttpOnly` same-site refresh cookie becomes possible later. It keeps the instant login paint that is the reason Pages exists. **If $0 is a hard line, (d1)**, on the condition that the signed client-address header ships first; it gets the same fixes for $0 but puts a proxy, a daily quota and new trust code in front of every API call. **(c) over (b)** if neither: the chosen path is on no list today, and (b) trades a measurable undercount for a minute's wait on every cold visit.

**Decision on point 3: (b), Leo's choice (2026-11-16, via the coordinator).** The SPA is served only from the Render service's `wwwroot`, on the API's own origin, and the GitHub Pages copy is retired. The trade-off, stated plainly:

- **Gained, for $0:** one origin for the page and the API. Brave Shields' and the filter lists' third-party rules no longer apply to any API call: this ADR's beacon, the health probe (#689) and #697's RUM. The app leaves the shared `llevintza.github.io` origin (ADR-0034 §3a). No CORS is needed, and a host-only first-party refresh cookie becomes possible later (a separate ADR-0024 revision).
- **Paid:** a visitor who arrives after 15 idle minutes waits **about a minute on Render's own loading page** before anything of ours paints. The login page's waking bar and maintenance message can't show during that minute, because our code isn't loaded yet. The app is down whenever Render is, and static files count against Render's free bandwidth.

What it means for this ADR:

- **Beacons (A-703-6):** the cold-visit wait happens before the SPA loads, so no beacon exists until the instance is up. When the SPA starts, `/api/health` answers at once and the queue opens. A beacon still never wakes the instance on its own: the page request already did. A visitor who gives up during the minute is never counted, because no code of ours ran. That is an undercount the dashboard can't see, and it is the price of (b).
- **`Origin` check (Decision 4):** once Pages is retired, the API's own origin is the only one accepted, so `CORS_ALLOWED_ORIGINS` can be emptied.
- **Beacon body:** `text/plain` stays (Decision 2). It costs nothing same-origin, and it keeps the endpoint working for a later cross-origin caller.

Follow-ups this decision creates are listed in the PR and in Consequences. They are **not** changed here.

### 4. The server aggregates

`POST /api/ui-events`, anonymous, in the API (a slice once ADR-0036 lands):

- **The request contract (A-703-4).** The body is `text/plain;charset=UTF-8` holding JSON (Decision 2). Minimal-API JSON binding would answer 415 to that, so the handler reads the raw body itself under the endpoint's own 2 KB request-size limit and parses it with the source-generated `DeskJsonContext`. The ADR-0019 metadata declares `text/plain` as the request content type, so the OpenAPI document matches what is accepted. The endpoint is anonymous and **never reads cookies or `Authorization`**, and never consults `HttpContext.User`: `sendBeacon` sends with credentials mode `include`, so if Decision 3 later brings a refresh cookie on the API's site, the beacon still can't become an authenticated call or tie an event to an account.
- **Input checks**, in order. Each answers 204 (a beacon ignores the status, and a 4xx would only give a probe something to learn). A batch or event that fails one is **dropped**: it adds nothing to `levisoft_ui_events_total`, only to `rejected_total` with the reason, once per dropped event:
  - `Origin` must be the API's own origin or one in `CORS_ALLOWED_ORIGINS` (`bad_origin`). This is noise filtering, not security: a script can forge it.
  - Body ≤ 2 KB and ≤ 20 events (`too_large`).
  - A `User-Agent` matching a short fixed list of crawler tokens (`bot`, `crawler`, `spider`, `headless`, and the like, kept in code) (`bot`), so JS-running crawlers don't inflate the counts (A-703-6).
  - The per-caller event budget, then the global cap (below).
  - Each event and route goes through the closed lists of Decision 1. Unlike the checks above, an unknown name is **not** dropped: it is counted as `other` and also ticks `unknown_event` or `unknown_route`.
- **Counter:** `levisoft_ui_events_total{service, event, route}` on the API's `Levisoft.CreditDesk` meter (ADR-0037), incremented once per accepted event. `service` is fixed by the server from the origin (`levisoft.creditdesk.web` for both copies of this SPA), never taken from the body.
- **Unique visitors: a daily-rotating salted hash, kept in memory only.**
  - At start and at each UTC midnight, the process draws a fresh 32-byte random salt (`RandomNumberGenerator`). It lives in memory only: never logged, persisted, exported or derived from a stored secret. The old salt is overwritten at rotation.
  - `visitor = first 8 bytes of HMAC-SHA256(salt, client address + "\n" + User-Agent + "\n" + service)`, hex. The client address is `ClientAddress`'s (#116), the same resolver the rate limits use. The raw address and User-Agent are never stored or logged.
  - The first time a `visitor` is seen under the current salt, the API increments `levisoft_ui_visitors_total{service}` and logs one structured line: `ui_visitor` with `service`, `visitor`, the salt's random 4-byte `salt_id`, and the first event's `route`. Later events from the same visitor under the same salt log nothing. The seen-set is a bounded in-memory set of 10,000 entries, cleared at each salt rotation. Past that (A-703-5), a new visitor's **events are still counted** in `levisoft_ui_events_total`, but the visitor is neither logged nor added to `levisoft_ui_visitors_total`, and `rejected_total{reason="visitor_cap"}` ticks once per such visitor event. A reason of its own lets the dashboard tell a busy day (`visitor_cap`) from a flood (`global_cap`).
  - Unique visitors per day are counted in Grafana from the log lines (LogQL: distinct `visitor` per `service` per day) or read off `levisoft_ui_visitors_total`.
  - **The free tier's restarts bias this upward, and that's accepted.** A new process draws a new salt, so a visitor who comes back the same UTC day after the service slept (15 idle minutes) counts twice. `salt_id` shows how many salts a day had, so the dashboard can show the bias. A salt derived from `ANALYTICS_KEY_SECRET` and the date would survive restarts, but anyone holding that secret could then recompute any day's salt and test guessed addresses against logged hashes (the IPv4 space is small); an in-memory salt can't be recomputed once it is gone. Privacy wins over the over-count.
- **Rate limiting, in three layers (A-703-1).** A beacon carries up to 20 events, so a limit per call alone would let one address submit 1,200 events a minute and fill a process-wide cap in seconds, wiping out every real visitor's counts for the rest of the minute. So:
  1. **Per call:** the endpoint stays in the `/api` group, so each call spends one token of the caller's bucket (60 a minute, keyed by `ClientAddress` when signed out, as the beacon always is). It is marked `NoDatabaseEndpoint` and joins the unscoped concurrency partition like the GA relay, so it holds no database permit and never waits behind its user's grid call.
  2. **Per caller, per event:** a partitioned fixed window of **60 accepted events a minute per `ClientAddress` key**, applied before the global cap. A real visitor clicking through every page in a minute sends a few dozen events (ADR-0014 measured 38–42 API calls for a fast click through all four pages, of which a handful are events). Events past the budget are **dropped** and counted as `rejected_total{reason="rate_limited"}`. The limiter's partitions idle out like the existing per-address ones, so memory is bounded by the active addresses.
  3. **Global:** a process-wide ceiling of **600 accepted events a minute** (a fixed window). Past it, events are **dropped** and counted as `global_cap`, so a flood can't grow log volume past the arithmetic above. With layer 2 in front, filling it takes **at least 10 addresses** each spending its whole budget, and the `rate_limited` and `global_cap` series show it happening. A distributed flood can still crowd out real events for a minute at a time; that is accepted for a demo's usage counts, and the counts' gap is visible, not silent.
  - What is counted when a cap trips: the dropped events are in `rejected_total` only; `levisoft_ui_events_total` holds accepted events alone, so a dashboard can show "accepted" and "dropped" side by side.
  - The per-caller key is only as good as `ClientAddress`. Decision 3's option (d) would put a proxy between the visitor and the API, which changes that (see there).
- No new timer: the salt rotates lazily on the first request after midnight.
- **Never touches the database.** It carries ADR-0019 OpenAPI metadata, and is classified as not portfolio-owned in the entitlement classification test (ADR-0021).
- **Tests the implementation ships** (from #698's acceptance): whitelist rejection (unknown event and route become `other` and are counted as rejected); no PII in attributes or log lines (an in-memory exporter sees no address, User-Agent, email or id); salt rotation (a fake `TimeProvider` across midnight gives a new hash for the same input, and the old salt isn't reachable); the per-call limit, the per-caller event budget (one address sending 20-event batches stops at 60 accepted events, and a second address is still counted) and the global cap; the `visitor_cap` path (events counted, no log line); the `bot` filter; a `text/plain` body accepted and an `application/json` one too, with a cookie or `Authorization` header on the request changing nothing; signed-out events counted; GPC/DNT handling (Decision 5).

### 5. Do Not Track and Global Privacy Control (settles #690's question)

**Decided (Leo, 2026-11-16, via the coordinator):** count GPC and DNT visitors in the **aggregate counters**, but leave them out of the **unique-visitor hash**. The server reads the request's own `Sec-GPC: 1` and `DNT: 1` headers (browsers send them with every request, beacons included), so the client can't be asked to opt itself in or out:

- `levisoft_ui_events_total` counts their events like anyone's: a count of page views per route is no identifier, is not sold or shared, and is what makes the numbers complete (#690's whole point).
- No `visitor` hash is computed and no `ui_visitor` line is logged for them; they add to `levisoft_ui_events_total` only, and the dashboard shows "visitors (excludes GPC/DNT)".

Why: GPC's legal force (CCPA/CPRA and several US state laws) is an opt-out of the **sale or sharing** of personal information and of targeted advertising; first-party aggregate counts are neither. DNT has no legal force in the US. So honouring them is a choice, not an obligation, and this splits it where the identifier-like part is. Rejected alternatives: ignore both entirely, or drop GPC/DNT visitors from everything, which brings #690's gap back.

### 6. Dashboards as code

- **Where:** `deploy/grafana/dashboards/*.json`, one file per dashboard, exported from Grafana with the data source as a template variable (`${DS_PROMETHEUS}`, `${DS_LOKI}`), no stack URL, no token, no org id. `deploy/grafana/README.md` says how to import. `deploy/` is the infra home (`deploy/AGENTS.md`); the folder isn't a governed path.
- **Dashboards:** traffic (page views per day and route), top routes, events by name, unique visitors per day (with the `salt_id` bias), the demo funnel (`request_demo` → approved access requests, the latter from #696's business counter), errors and latency (ADR-0037's API meters), and Web Vitals (#697).
- **Provisioning:** Leo imports the JSON by hand at first (no new secret, nothing for CI to call). Automating it later is a `[workflows]` PR: a job on `main` that `POST`s each file to the Grafana HTTP API with a service-account token scoped to one folder (Editor), held as a secret in the `production` environment only. Not in this ADR's implementation PR.
- **A check in the implementation PR:** a `node --test` file that parses every dashboard, fails on a hard-coded data-source uid, stack URL or anything token-shaped, and checks each `levisoft_ui_*` metric it queries exists in the API's meter.

### 7. Privacy and the law (not legal advice; the reasoning, recorded)

- **What is processed.** The event name and route pattern our code produced. The client address and User-Agent are read, in memory, to compute a hash under a salt that is gone within a day and was never stored; then they are discarded. Nothing is written to the visitor's device. Nothing goes to a third party except Grafana Cloud, which stores aggregate counts and the salted hashes as our processor (its DPA, chosen in ADR-0037).
- **US state privacy laws** (CCPA/CPRA and its peers): a first-party count with no persistent identifier, shared with no third party and used for no advertising, is not a "sale" or "sharing". GPC is honoured for the one identifier-like element anyway (Decision 5).
- **EU/UK ePrivacy (Art. 5(3)) and GDPR.** No cookie or storage is read or written. Regulators read "access to the terminal" broadly, and an IP address is personal data under GDPR, so the design keeps to what the audience-measurement exemptions generally require: a single purpose (audience measurement), strictly aggregate output, first-party only, no cross-site or cross-day linking, no sharing beyond a processor, and a short-lived identifier. That is generally treated as exempt from consent; the lawful basis for the transient processing is legitimate interest. The `/privacy` page says so in plain words.
- **No banner.** GA4's banner goes with GA4 (Decision 8). If a future change adds anything persistent or identifying, this section is re-done before it ships.
- **`/privacy` update (follow-up, in the implementation PR):** replace the Umami and GA sections with "Usage counts: pages opened and features used are counted on our own server, without cookies or any identifier. A one-day code computed from your network address and browser, which we can't reverse, counts unique visitors; with Global Privacy Control or Do Not Track on, it isn't computed. Counts are kept in our monitoring service for its retention period." Keep the sign-in security and DB-IP sections (ADR-0034 §8).

### 8. Retiring GA4 and Umami, and what this supersedes

- **Parity window:** once A is live in production, all three run in parallel for **14 days**. Every day, compare page views per day and the top 5 routes from A, Umami (tag `cda`) and GA4. Expected order: A ≥ Umami ≥ GA4, since A also counts GPC/DNT, signed-out and listed-host visitors. A passes when its daily page views are ≥ Umami's on at least 12 of 14 days and its top-5 routes match Umami's set. A miss is investigated (a dropped beacon path, a list rule) before anything is removed.
- **Then, in one PR:** remove the Umami sender, the GA sender and consent banner, `desk.analytics-consent` and the `desk.ga-*` keys (cleared on next load), `POST /api/analytics/ga` (`GaRelay`), the `/health` `analytics` object and `ANALYTICS_UMAMI_WEBSITE_ID` / `ANALYTICS_GA_*` settings, `https://gateway.umami.is` from `AppCsp`, and the related tests. **A `[workflows]` PR** removes `https://gateway.umami.is` from the Pages meta CSP and the `perf/security-headers.mjs` expectation.
- **Leo (`type:ops`, needs-owner):** delete the app's GA4 property and stop the app's `cda` tag on the shared Umami website; remove the Render env vars.
- **This ADR supersedes the client analytics part of ADR-0034:** Options A and U, Decision 2 (A1 Umami sender, A2 GA4 relay), Decision 3 (the Umami CSP host), and the Umami and GA paragraphs of Decision 8. **Still in force:** Decision 1 (the pseudonymous key, used by sign-in telemetry), Decisions 4–7 (sign-in telemetry, retention, heuristics, DB-IP) and Amendment 1. ADR-0034's status line records this.
- **#690** is closed by Tech Coordinator as superseded once Decision 5 is settled; **#645** gets a comment pointing here.

## Consequences

- **Easier:** complete counts (signed-out, GPC/DNT and most ad-blocked visitors) on Leo's own Grafana dashboards next to the API's traces and metrics, with no banner, no vendor script, no cookie and no new service. Any Levisoft site can post to a relay with its own `service` label. Two vendors, a Render secret and a CSP host go away after parity.
- **Harder, or accepted:**
  - No per-user analytics any more: the pseudonymous `user_id` in GA4 goes. Per-account sign-in history stays in the Access monitor (ADR-0034 §4–6).
  - No country, referrer, campaign or device breakdown: ADR-0034's GA source reporting was already best-effort. Adding any of them is a new label and a new budget check.
  - Unique visitors are over-counted when the free instance restarts within a day; `salt_id` makes the bias visible.
  - Grafana Free's 14-day retention limits trends to two weeks unless a dashboard snapshot or a recording rule is kept; a longer view is a paid tier or a later ADR.
  - The counts depend on #696's exporter being configured on Render; while the endpoint is unset, events are counted into nothing.
  - **Decision 3 is (b):** cold visits wait about a minute on Render's loading page, visitors who give up in that minute are never counted, the app is down whenever Render is, and Render serves the static files out of its free bandwidth. In return, the cost is $0 and there is one origin.
  - **Beacons and Render's sleep (A-703-6).** A visitor's page wakes the free instance through the `/api/health` probe, as today; beacons wait for that probe and never wake it on their own (Decision 2). That isn't a keep-awake pinger, since only a visit triggers it, but JS-running crawlers wake it the same way the probe already lets them, and the `bot` filter only keeps them out of the counts, not out of the wake.
  - **Open decisions (A-703-7):** Decisions 3 and 5 are both settled (Leo, 2026-11-16). The implementation PR still waits for ADR-0037 to merge.
- **Follow-ups:**
  - Implementation PR (#698, after #696): Decisions 1, 2, 4, 5, 6 and the `/privacy` text, with the tests in Decision 4.
  - **From Decision 3 (b):**
    - `[workflows]` PR (Helms signs off): retire the Pages deploy (`pages.yml`) and with it the Pages meta CSP, its `pages-script-check.mjs` and `perf/security-headers.mjs` Pages expectations. That also removes the Pages copy's `https://gateway.umami.is` host, so Decision 8's Pages-CSP step falls away.
    - Leo (`type:ops`): move the canonical URL and the Search Console property (#683, #684) to the Render host; turn off GitHub Pages for the repo; then empty `CORS_ALLOWED_ORIGINS` on Render, so CORS narrows to same-origin only.
    - The cross-site parts of #702 (#689: the probe written for a cross-site caller) and of #697 (the RUM relay through our own origin, and `traceparent` in CORS) simplify, because there is no second origin. `/api/health` itself stays (Decision 3).
    - README §4 and ADR-0024 (the Pages front end) get revised for one origin, with the cold-start trade-off and the beacon effect noted above (A-703-6).
  - `[workflows]` PR: the optional dashboard provisioning job.
  - Leo (`type:ops`): dashboard import; GA4 property and Umami tag removal after parity.
- **Revisit** if the series count nears 2,000 (a fifth of the free 10k), if Grafana's free tier changes, if an EasyPrivacy rule starts matching `/api/ui-events`, or if Leo wants per-user or per-country analytics again.
