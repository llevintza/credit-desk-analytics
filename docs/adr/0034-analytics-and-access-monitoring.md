# ADR-0034: Analytics and access monitoring: pseudonymous key, Umami and GA4 without third-party script, server-side sign-in telemetry

- **Status:** Proposed. **Superseded in part by [ADR-0038](0038-first-party-cookieless-metrics.md)** (2026-11-16, #698): the client analytics (Options A and U, Decisions 2 and 3, and the Umami and GA paragraphs of Decision 8) once its 14-day parity window passes; the pseudonymous key, sign-in telemetry, heuristics and DB-IP stay in force.
- **Date:** 2026-11-11
- **Phase / PR:** epic #645, story #646 (docs only); built by #647 (web), #648 (API), #649 (admin page), #650 (Leo: accounts and secrets), plus a `[workflows]` story for the Pages CSP (Consequences)

## Context

External users will soon get access (epic #645). Leo wants two things: usage analytics (who uses the app, from where, why), and per-user sign-in monitoring so he can trace a possible breach (one account used from several places, password guessing). His decisions D1 to D4 on #645 are settled:

- **D1.** Each user gets a stable pseudonymous key, `HMAC-SHA256(server secret, user id)`, truncated, with a short display label. Only an admin view maps a key back to an account. Emails and names never reach GA or Umami.
- **D2.** Umami Cloud, cookieless, on every page. Its website id is configured at runtime (a Render env var served to the SPA), never committed.
- **D5 (Leo, 2026-11-12, settled in this ADR's review).** Umami Cloud's free Hobby plan allows **one website** (and 100K events a month), and the account's blog already uses it; Leo won't open more free accounts. The app **shares the blog's website id** (U1 below): its events carry the tag `cda` and event names prefixed `cda-`, and are sent only from the Render host or from `llevintza.github.io` under `/credit-desk-analytics/`.
- **D6 (Leo, 2026-11-12, settled in this ADR's review).** GA4 runs on the free standard tier **together with** Umami, not instead of it, on **its own GA4 property**, separate from the blog's. Google allows 2,000 properties per Analytics account (Google Analytics Help, answer 9304153), and standard GA4 is free of charge. The property has one web data stream for the app. The server-side Measurement Protocol (A2) sends to that stream's measurement id with that stream's API secret. Roles:
  - **Umami** (the shared website, tag `cda`): cookieless usage counts for every visitor.
  - **GA4** (the app's own property): consented usage, region (country), source where it can be attributed, and the pseudonymous `user_id`.
  - **The server-side access monitor:** security (Decisions 4–6).
- **D3.** GA4 only after consent, through a small banner; Do-Not-Track is respected. The CSP opens only the hosts the analytics need.
- **D4.** Security signals come from the server: the API records every sign-in attempt and runs the breach heuristics itself.

Constraints this ADR has to meet:

- **The Pages origin is shared.** Production users load the SPA from GitHub Pages at `https://llevintza.github.io/credit-desk-analytics/`. Every Pages site on the account shares that origin, and the SPA keeps the refresh token in the tab's `sessionStorage` (ADR-0024). The rule "no Pages site on the account loads untrusted third-party scripts" (accepted by Leo 2026-10-11) is enforced by `.github/scripts/pages-script-check.mjs` (#355): it fails on any script that isn't a file of the site, on a script element created at run time, and on a meta CSP whose `script-src` isn't `'self'`.
- **Free tiers.** No pinger, no new timer that wakes Neon (README §7.2). The database stays under the 350 MB budget (README §5.4, §10), and every `app.*` table also counts toward the reseed peak guard (`SeedRunner` adds the current `pg_database_size` to the new data and refuses above `SEED_CAP_MB` = 700). After #630 (ADR-0033 amendment), production holds **~343 MB**, 7 MB under 350 MB before `app.audit` grows, and the next reseed estimates **677 MB**, 23 MB under 700 MB (and 677 + ~270 MB of Neon change history = 947 MB < 1 GB). Whatever this ADR adds must fit inside those margins.
- **Web budget.** Initial JS + CSS < 500 KB Brotli (README §10). Today's main measures **122.3 KB** (`npm run build`, `bundle-budget.mjs`, this branch's base `0963da4`).
- **No PII.** The current login path writes the **raw attempted email** into `app.audit.user_name` for every failed login, including identifiers that match no account (`AuthEndpoints.Refused`). This ADR ends that.
- ADR-0021 entitlements (the admin page reads no portfolio data, so it is exempt like `/api/admin/usage`), and ADR-0022 retention (purge on write plus the existing idle check).

## Options considered

### A. How the analytics reach the vendors (the Pages script rule)

1. **A1. Umami through our own bundled sender.** A ~60-line module in the SPA posts page views and named events to Umami's documented collection API (`POST https://gateway.umami.is/api/send`, no token needed). No Umami script is loaded. Only `connect-src` widens, by one host.
   - Variant **A1b**, vendoring Umami's `script.js` as a pinned own file with an integrity hash, was rejected: the tracker reads its configuration (`data-website-id`) from its own `<script>` tag, so a runtime website id (D2) needs either a script element created at run time (which the #355 check forbids) or the id baked in at build time (which D2 forbids).
2. **A2. GA4 through the server-side Measurement Protocol only.** After consent, the SPA sends batched `page_view` and named events to its own API; the API forwards them to `https://www.google-analytics.com/mp/collect` with the `api_secret`, which never leaves the server (Google: the secret "is private. Don't expose it in the client-side code"). No `gtag.js` in the browser.
3. **A3. The GA client script on the Render origin only.** The Render-served copy loads `gtag.js` after consent; the Pages copy never does.
4. **A4. Amend ADR-0024 and the #355 check** to allow one third-party script, `https://www.googletagmanager.com/gtag/js`, created at run time after consent, on both origins. Governed (`.github/scripts/`, `pages.yml`): needs Leo and Helms.
5. **A5. Umami's hosted `script.js`** from `cloud.umami.is` on every page (the vendor's default). Same rule change as A4, for a cookieless tool that has a script-free alternative.

### U. Which Umami website (the Hobby plan's one website, D5)

1. **U1. Share the blog's website id.** App events are told apart by hostname, by path (`/credit-desk-analytics/` on the Pages host), by the Umami `tag` field (`cda`; Umami's overview filters by tag) and by a `cda-` prefix on event names. The 100K events a month are shared with the blog. **Chosen by Leo (2026-11-12).**
2. **U2. No Umami for the app:** GA4 (consented users only) and the access monitor (sign-ins only). **Rejected:** the users who don't consent to GA, likely most of them, would be invisible, and D2 asked for cookieless counts of everyone.
3. **U3. Self-host Umami** (MIT; Node 20.19+ and PostgreSQL 12.14+) as a second Render free service with a second Neon project (Neon Free allows 100 projects, 1 GB each). **Rejected:** Render's 750 free instance hours a month are per workspace, so a second always-hit service eats the app's hours. It spins down after 15 idle minutes, so the first hits after a sleep wait ~1 minute or are lost. Every page view would also wake a second Neon compute, and there would be another service to patch.
4. **U4. Another cookieless free tool.** GoatCounter's hosted service is free "for reasonable public usage", cookieless, and can count without its script (a `/count` image GET). **Rejected:** it has no user id, so D1's key can't be attached. Its CSP host contains the account's site code, a vendor-account value that would sit in the repo. Its retention isn't stated. And it would be a third vendor for one demo.

### B. Coarse location of a sign-in (free only)

1. **B1. A proxy country header.** Render documents no country header; its web-service docs describe the load balancer forwarding requests and name none. Cloudflare's `CF-IPCountry` is free but is added only by the zone that proxies the request, when its owner turns on IP Geolocation or the "Add visitor location headers" transform (Cloudflare docs, `fundamentals/reference/http-headers`, `network/ip-geolocation`). The `onrender.com` zone isn't ours, and the API has no zone of its own. **Not available.**
2. **B2. DB-IP "IP to Country Lite"** in the image, read with the MaxMind DB reader (`MaxMind.Db`, Apache-2.0). Licence CC BY 4.0, no account or key, redistribution allowed with attribution ("a link back to DB-IP.com on pages that display or use results"). MMDB download 8.1 MB (`dbip-country-lite-2026-11.mmdb.gz`, 732,796 records), updated monthly.
3. **B3. MaxMind GeoLite2 Country.** Free, but needs an account and a licence key, its EULA forbids disclosing the data to a third party without MaxMind's written consent (§6.1), which a public repo or image would do, and old copies must be destroyed within 30 days of each release (§6.3). **Rejected** for a public repo.
4. **B4. None.** No country; the "several places" heuristic counts distinct client addresses instead.

### C. Where sign-in events live

1. **C1. Rows in `app.audit`** (ADR-0022). Its columns (user name, endpoint, status, rows, ms, cache) have no place for a key, an address key, a country or a user agent family without widening a hot table that the Usage page scans.
2. **C2. A dedicated `app.sign_in_event` table** with its own retention, purged by the ADR-0022 mechanism.

## Evaluation

### A. Script options: what each does to the refresh-token exposure and the payload

Sizes measured on 2026-11-11 by loading each URL in a browser tab and reading Navigation Timing (`encodedBodySize` / `decodedBodySize`) and the response headers:

| | Raw bytes | On the wire | Encoding | Cache |
|---|---|---|---|---|
| `https://cloud.umami.is/script.js` | 9,246 | **4,334 B** (4.2 KB) | br | `public, max-age=86400` |
| `https://www.googletagmanager.com/gtag/js?id=G-…` | 445,191 | **156,911 B** (153.2 KB) | zstd (gzip 156,008 B) | `private, max-age=900` |

The gtag file is the stub served for a placeholder id; a real property's is the same order. Its text references `cct.google/taggy/agent.js`, `adservice.google.com`, `pagead2.googlesyndication.com`, `ad.doubleclick.net` and `stats.g.doubleclick.net`, and it creates further script elements at run time.

| Option | Third-party code on the app's origin | Refresh-token exposure | Added to what the browser loads | CSP change | Governed change |
|---|---|---|---|---|---|
| **A1** Umami own sender | none | **unchanged** | ~0.5–1 KB br in the initial bundle (estimate; #647 measures it with `bundle-budget.mjs`), one ~0.4 KB POST per page view | `connect-src` + `https://gateway.umami.is` | the Pages meta CSP line in `pages.yml` |
| **A2** GA4 Measurement Protocol | none | **unchanged**; the `api_secret` stays on Render | ~0.3 KB of SPA code, one POST to our API per batch (≤ 25 events, Google's per-request limit) after consent | none for GA | none for GA |
| **A3** gtag on Render only | Google's tag on the Render origin | Render-origin users: Google's code can read that tab's tokens. Pages users: unchanged, **but GA then sees almost no real traffic** (production users are on Pages) | 153.2 KB per 15 minutes, 445 KB to parse, Render copy only | API `AppCsp`: `script-src`, `connect-src`, `img-src` | none |
| **A4** amend ADR-0024 | Google's tag, and what it loads, on the shared `llevintza.github.io` origin | **widened**: for every consenting user, Google's tag pipeline can read `desk.refresh` in `sessionStorage`, on every Pages site of the account | 153.2 KB per 15 minutes on top of the 122.3 KB initial (275.5 KB if it counted; it doesn't, the budget measures site files) | both CSPs, three directives | `pages-script-check.mjs` and `pages.yml` (Leo + Helms) |
| **A5** hosted Umami script | Umami's script on every page | **widened**, for every visitor (no consent step) | 4.2 KB per day | `script-src` + `connect-src` | same as A4 |

What A2 costs: Google states the Measurement Protocol is meant to "augment automatic collection through gtag" and that server-only use may give "only partial reporting". Engagement metrics need `session_id` and `engagement_time_msec`, which the SPA sends with each event. Location comes from `user_location.country_id` (our own B2 lookup, so no client IP goes to Google) and device from `device.browser` / `device.operating_system`. GA4 doesn't log or store IP addresses ("IP masking is not necessary", Google support 2763052), and A2 sends none anyway. Umami (A1) carries the primary usage view (pages, events, countries from its own cookieless lookup), so a partial GA report is acceptable. A1 and A2 keep the #355 check as it is.

### B. Location sources

| Criterion | B1 header | B2 DB-IP Lite | B3 GeoLite2 | B4 none |
|---|---|---|---|---|
| Available to us | **no** (no documented Render header; `CF-IPCountry` is the zone owner's) | yes | yes, with an account | yes |
| Cost | — | free | free | free |
| Licence | — | CC BY 4.0, attribution link | EULA: no disclosure to third parties without consent | — |
| Fits a public repo / image | — | yes | **no** | yes |
| Size | 0 | 8.1 MB download (MMDB, gzip), memory-mapped | not published on the docs pages read | 0 |
| Freshness | — | monthly | MaxMind's releases; old copies destroyed within 30 days | — |
| Breach heuristic H3 | — | distinct **countries** per key (robust to mobile address churn) | same | distinct **addresses** per key (false positives on mobile and VPN churn) |

### C. Storage: bytes per 1,000 sign-in events (measured)

The proposed table (C2), with the three lookups the heuristics and the purge need, filled with 100,000 events over 90 days (60 accounts, a 10% tail of unknown identifiers, 2,000 addresses), on the ADR-0032 pinned `postgres:17-alpine`, trust auth, a throwaway container:

```
$ perf/signin-event-size.sh
total_bytes 22118400
indexes_bytes 13721600
heap_bytes 8364032
bytes_per_1000_events 221184
rows 100000
avg_tuple_bytes 74.5
app.sign_in_event_pkey 2260992
app.ix_sign_in_event_subject_at 4005888
app.ix_sign_in_event_address_at 5193728
app.ix_sign_in_event_at 2260992
```

**221 KB per 1,000 events** (heap 83.6 B/row, indexes 137.2 B/row). The same script measures `app.access_alert` (Decision 6) at **327 B per alert** (2,000 alerts: 655,360 B). Today each login also writes an `app.audit` row of ~193 B (README §5.4); C2 moves the attempt detail out of `app.audit`, but the login audit row stays for the Usage page, so the net cost is the full 221 B per event.

**The cap has to fit the headroom, not just the expected volume.** The margins after #630 are 7 MB to the 350 MB budget and 23 MB to the 700 MB reseed cap (Context). A first draft of this ADR capped the table at 100,000 rows (22.1 MB, peaking at 24.3 MB), which would have used up the whole reseed headroom by itself and taken the database over 350 MB. So the cap is set from the margin:

| Volume (90-day retention) | Rows | Size |
|---|---|---|
| expected: ~40 accounts × ~2.5 sign-ins a day ≈ 100/day | 9,000 | 2.0 MB |
| **cap `SIGNIN_EVENT_MAX_ROWS` = 20,000** (2.2× the expected 90 days) | 20,000 | 4.42 MB |
| peak: the cap + the early-purge trigger of 2,000 rows | 22,000 | **4.87 MB** |
| `app.access_alert` at its cap `ACCESS_ALERT_MAX_ROWS` = 2,000 | 2,000 | **0.65 MB** |
| **both tables at their peak** | | **5.5 MB** |

| Check | Arithmetic | Result |
|---|---|---|
| Database budget (post-#630) | 343 + 5.5 | **348.5 MB ≤ 350** (1.5 MB left) |
| Next reseed peak vs `SEED_CAP_MB` | 677 + 5.5 | **682.5 MB ≤ 700** (17.5 MB left) |
| Reseed peak + Neon change history vs 1 GB | 682.5 + 270 | **952.5 MB < 1,024** |

An attack can't grow either table past these numbers. The login endpoint takes 5 attempts a minute per address (README §7.2). Rejected (429) attempts are sampled at one event per address per minute. Both caps are enforced by the purge (Decision 5). Under a long spray the cap means the oldest events go before 90 days, so the window the admin can look back over shrinks to the newest 20,000 attempts; that's the price of the budget. The 1.5 MB left under 350 MB is not this ADR's to spend: `app.audit` already grows into the same margin (Consequences).

## Decision

### 1. Pseudonymous key (D1)

- **Secret:** `ANALYTICS_KEY_SECRET`, at least 32 random bytes, base64, set in the Render dashboard (`sync: false`, like `DEMO_ACCOUNTS_JSON`), never in git, CI or the `production` GitHub environment (it is an app runtime value). Unset: the analytics identify and the sign-in telemetry are off and the app logs one warning at start; set but shorter than 32 bytes after decoding: start-up fails, naming the variable and nothing else.
- **Subject key:** the first **8 bytes (64 bits)** of `HMAC-SHA256(secret, "desk.user.v1:" + user id)`, where the user id is Identity's `Id`. Written as 16 lowercase hex characters when sent out (GA `user_id`, Umami `id`, which allows 50 characters) and stored as `bigint` (the same 8 bytes, signed).
- **Unknown identifiers:** an attempt whose identifier matches no account stores the key of the **normalised identifier**, `HMAC-SHA256(secret, "desk.ident.v1:" + normalise(identifier))`, never the raw value. `normalise` is trim, then Identity's `ILookupNormalizer.NormalizeEmail` (the same form `FindByEmailAsync` uses). The different prefixes keep the two namespaces apart. Anyone with the secret can test whether a given email was tried (the admin view offers that lookup); without it, the key reveals nothing.
- **Client address key:** `HMAC-SHA256(secret, "desk.addr.v1:" + address)`, 64 bits, from the `ClientAddress` resolver (#116). The raw address isn't stored.
- **Display label:** `u-` plus the first 6 hex characters (e.g. `u-3f9a2c`). Labels are for reading, not identity: at 10,000 users two labels share a prefix with probability ≈ 95% (24 bits), so the admin view always carries the full key next to the label.
- **Collision math (64 bits, birthday bound p ≈ n² / 2⁶⁵):**
  - 10,000 users: 10⁸ / 3.69 × 10¹⁹ ≈ **2.7 × 10⁻¹²**.
  - With 1,000,000 distinct unknown identifiers in the same space: 10¹² / 3.69 × 10¹⁹ ≈ 2.7 × 10⁻⁸.
  - For comparison, 32 bits at 10,000 users gives ≈ 1.2% and 48 bits ≈ 1.8 × 10⁻⁷.
  - **Collision check:** the admin mapping computes the key of every account (tens today) and reports any duplicate; a unit test asserts distinct keys over 10,000 generated ids.
- **Where it is computed:** only on the server. The signed-in SPA reads its own key as `analyticsKey` on `GET /api/me`. A key for an unknown identifier never leaves the server.
- **Rotation:** rotate only on a suspected leak of the secret. All keys change at once: GA and Umami count every user as new from then on, and the stored events keep their old keys. Setting the old value as `ANALYTICS_KEY_SECRET_PREVIOUS` lets the admin view resolve old keys until the retention window has passed (90 days), then it is removed. Heuristic windows (hours) restart at the rotation, so a pattern that spans the rotation instant isn't flagged: an accepted gap.

### 2. Client analytics (D2, D3): A1 + A2, no third-party script

- **Runtime configuration** on the existing anonymous, static `GET /health` (the login page already calls it to wake the server and read maintenance mode). It gains an `analytics` object: `{ "umamiWebsiteId": "<id>" | null, "gaEnabled": true | false }`, from `ANALYTICS_UMAMI_WEBSITE_ID` (a UUID; anything else is treated as unset with a warning) and from `ANALYTICS_GA_MEASUREMENT_ID` + `ANALYTICS_GA_API_SECRET` both being set. `/health` still touches no database. The GA measurement id and secret are never sent to the browser.
- **Umami (A1):**
  - The SPA's own sender posts to `https://gateway.umami.is/api/send` (`type: "event"`, payload `website`, `hostname`, `url`, `title`, `language`, `screen`, and `id` = the key once signed in).
  - **The blog's website, shared (U1, D5).** `ANALYTICS_UMAMI_WEBSITE_ID` holds the blog's existing website id, which Leo sets on Render (#650). App data is kept apart by four marks:
    - **Hostname and path:** the sender sends only when the hostname is the Render host, or the hostname is `llevintza.github.io` **and** the path starts with `/credit-desk-analytics/`. This is the equivalent of the tracker's `data-domains`, plus a path rule.
    - **Tag:** every payload carries `tag: "cda"`, so the Umami overview filters the app's traffic from the blog's.
    - **Event names:** every name is prefixed `cda-`.
    - **No shared code:** the app never loads the blog's tracker or reads its `window.umami`.
    Local, compose and CI runs send nothing: the hostname doesn't match, and they have no website id.
  - **The shared quota.** Hobby allows 100K events a month for the blog and the app together. The app's estimate:
    - about 100 sessions a day × ~12 route changes = 1,200 page views a day;
    - about 3 named events per session = 300 a day;
    - about 50 login-page views a day.
    That is **~1,550 a day, ~46,500 a month**, leaving ~53,500 for the blog. The sender keeps it bounded: a page view only when the route pattern changes, never on grid scrolling, sorting or filtering; named events only from the closed list; no server-side Umami events (Decision 4). Umami's pricing page says collection isn't interrupted over the limit and extra events are billed, so Leo watches the usage figure in Umami. If the app nears ~60K a month, the fallback is sampling page views in the sender, not a second account.
  - **Page views per route:** on each router navigation, the route **pattern** (`/deals/:id`, never the id or the query string, which can carry grid filters) and a fixed page title. No referrer is sent.
  - **Named events** (a closed list in one file, #647 settles it), each prefixed `cda-`: e.g. `cda-login`, `cda-export-csv`, `cda-preset-saved`, `cda-preset-applied`, `cda-lab-switch`, `cda-request-demo`. Event data carries only enumerations and counts, never free text, emails, portfolio or position ids.
  - Do-Not-Track or Global Privacy Control (`navigator.doNotTrack === "1"`, `navigator.globalPrivacyControl === true`) turns the sender off. Umami is cookieless, so it needs no consent (D2).
- **GA4 (A2):**
  - Off unless both GA variables are set. The consent banner is shown only to signed-in users without DNT or GPC, once, with **Allow** and **Decline** as equal buttons; the choice is kept in `localStorage` (`desk.analytics-consent`, `granted` or `denied`) and can be changed from the privacy notice. Nothing is sent before **Allow**.
  - After consent the SPA batches `page_view` (same route pattern) and the named events, with a random `client_id` kept in `localStorage` after consent, `session_id` and `engagement_time_msec`, and posts them to `POST /api/analytics/ga` (signed in only, at most 25 events per call, one call per 30 s or on page hide). The API adds `user_id` = the key, `user_location.country_id` (B2) and `device` from the user agent family, and forwards to Measurement Protocol with the `api_secret`. Best effort: never retried, never touching the database, no database permit. Requirements for #648:
    - It carries ADR-0019 OpenAPI metadata.
    - It is classified as not portfolio-owned in the entitlement classification test.
    - Its 2 s outbound timeout runs on a token linked to the request's `CancellationToken`.
    - It is charged one token of the per-user bucket **before** anything is forwarded, so a client can't amplify outbound calls (one inbound call → at most one outbound call of ≤ 25 events).
  - No `ip_override`, no Google Signals, no ads features. Withdrawing consent stops the sends and deletes `client_id`.
  - **The property (D6):** the app's own GA4 property with one web data stream. `ANALYTICS_GA_MEASUREMENT_ID` and `ANALYTICS_GA_API_SECRET` come from that stream, never from the blog's property. Data retention is set to 14 months, the longer of standard GA4's two options (2 or 14).
  - **Source:** the session's first `page_view` carries `page_referrer`, the referring **origin** only, and the landing URL's `utm_source`, `utm_medium` and `utm_campaign` as event parameters. Google documents no traffic-source attribution for sessions sent only through the Measurement Protocol, and its `campaign_details` event reaches BigQuery only, not the reports. So GA's source reports may show `(not set)` for these sessions. Source is best-effort, and full attribution would need the client tag (A4).

### 3. CSP: exact host additions, and the ADR-0024 amendment

- **API-served copy** (`SecurityHeaders.AppCsp`, #647): `connect-src 'self'` becomes `connect-src 'self' https://gateway.umami.is`. Nothing else changes: `script-src 'self'`, `img-src 'self' data:`.
- **Pages copy** (the meta CSP that `pages.yml` writes): `connect-src 'self' <API origin>` becomes `connect-src 'self' <API origin> https://gateway.umami.is`. That edit is governed: it goes in its own `[workflows]` story, reviewed by Leo and Helms (Consequences). `pages-script-check.mjs` doesn't change: no script source, script element or `script-src` changes.
- **How it fits ADR-0024:** the rule "no Pages site on the account loads untrusted third-party scripts" **stands unchanged**. This ADR amends ADR-0024 only in its "No HTTP security headers on Pages" consequence: the meta CSP's `connect-src` names one more exact host. A `connect-src` host can receive what our own code sends; it can't run code on the origin. `perf/security-headers.mjs` (as changed by #643) updates its expected `connect-src` in #647.
- No wildcard, no `'unsafe-inline'`, no `script-src` host. A later move to A4 would be a new ADR revision with Leo and Helms.

### 3a. Finding for Leo: the blog's Umami script already runs on this app's origin

The blog at the root of `llevintza.github.io` loads Umami's hosted `script.js`. That is a third-party script on the **same origin** as this app (an origin has no path), so ADR-0024's account-wide rule ("no Pages site on the account loads untrusted third-party scripts") is not met today. The #355 check can't see the blog repo, as ADR-0024 already notes. What a script on a blog page can reach:

- **`localStorage`: all of it.** It is shared by the whole origin. This app keeps no token there, but this ADR's `desk.analytics-consent` and the GA `client_id` would be readable and writable, and so is every other app key in `localStorage` (preferences). Consent read from `localStorage` is therefore advisory: the server only forwards GA events from signed-in users, and a forged consent value can only make that user's own counts appear.
- **`sessionStorage`: per tab, but not per site.** A blog page in **another** tab can't read this app's `desk.refresh`. A blog page in the **same tab** can: a user who goes from the app to the blog (a link, the back button, typing the address) keeps the same origin's `sessionStorage` in that tab, and the blog's script can read the refresh token that the app left there.
- **Same-origin windows.** A blog script can `window.open('/credit-desk-analytics/')`; the new window is same-origin, so the opener can script it, read its `sessionStorage` and its in-memory access token once the user signs in there. (The app refuses to start inside a frame since #66, so the iframe route is closed; the pop-up route isn't.)
- **Service workers** need a same-origin script file, so a third-party script alone can't register one; the blog would have to serve the file. Noted, not a current path.

So the blog's Umami script widens the ADR-0024 exposure today, independent of this ADR. This ADR adds nothing to it (A1 and A2 put no third-party script on the origin). **Follow-up for Leo, out of scope here (blog repo):** either move the blog to a script-free sender like A1, or accept the exposure explicitly in an ADR-0024 note, which then should also say whether this app should clear `desk.refresh` when the tab leaves the app (a `pagehide` handler can't stop a same-tab read after a back-navigation from bfcache, so it's a partial mitigation). The long-term fix remains this app's own origin (a custom domain, ADR-0024 option 1).

### 4. Server-side sign-in telemetry (D4)

- **Outcomes** recorded on every `POST /api/auth/login` (enumerated `smallint`): `success`, `wrong_password`, `unknown_account`, `locked_out` (the account was locked, or this failure locked it), `not_allowed` (disabled, expired or role-less: today's `Refused` paths), and `rate_limited` (the login limiter's 429, sampled at one event per address per minute, with no subject because the body isn't read). The response, and the ADR-0005 / #230 timing floor, don't change: every refusal is still the same 401 at ≥ 500 ms.
- **Table `app.sign_in_event`** (C2, the measured shape): `id bigint identity`, `at timestamptz`, `subject_key bigint null`, `address_key bigint`, `outcome smallint`, `known boolean`, `country char(2) null`, `ua_family varchar(32) null`; indexes `(subject_key, at)`, `(address_key, at)`, `(at)`. Expand-only migration (README §14.4).
- **User agent family:** browser and OS family only (`Chrome/macOS`, `Firefox/Linux`, `Other/Other`), parsed by a small fixed table in the API; never the full string, never a version.
- **Country:** B2 when the database file is present; `null` otherwise (B4 behaviour). The file is optional at run time: local, compose, CI and Testcontainers runs have none.
- **`app.audit`:** login rows stay (the Usage page counts them), but `user_name` on a `login_failure` row becomes the account's own user name when the identifier matched an account, and `null` when it didn't. The raw attempted identifier is never written anywhere again.
- **Writing:** through the existing `AuditQueue` batch writer, off the request path, so a slow or failing insert never delays a login.
- **No server-side Umami event.** An earlier draft had the API post a `sign_in` event to Umami. That needed a browser-like `User-Agent` on a server sender, and Umami's documents don't say whether that's within their terms. It would also spend the shared quota (D5) and place every event at Render's region. It's dropped: `app.sign_in_event` and the Access monitor cover sign-ins, and the SPA's `cda-login` event counts successful ones in Umami.

### 5. Retention and the size cap

- **Settings** (whole numbers; any other value keeps the default and logs a warning):
  - `SIGNIN_EVENT_RETENTION_DAYS`: default **90**, range 1–365.
  - `SIGNIN_EVENT_MAX_ROWS`: default **20,000**, range 1,000–40,000.
  - `ACCESS_ALERT_MAX_ROWS`: default **2,000**, range 100–5,000.
  - The ranges' upper ends are what the budget can take with nothing else growing: 40,000 rows ≈ 8.8 MB, which is already over the 7 MB margin, so raising past the default needs the §C re-check first.
- **The purge** uses the ADR-0022 mechanism, with no timer or slot of its own:
  - **After a write:** when a sign-in event batch is written and a purge is due. It is due at most once per 24 h per process, or early once **2,000** events have been written since the last purge.
  - **When idle:** `app.sign_in_event` and `app.access_alert` join the **shared idle timer**, `RetentionPurgeTimer` (`src/Desk.Api/Retention/`, #654; ADR-0022 amendment 2026-11-11), as one more slot, registered with `AddRetentionSlot<…>()` in `Program.cs`. When any slot is due, that timer runs every slot and force-claims the rest in the same wake: an `IsDue` clock check, never a second daily wake.
  - **Order:** old rows by `at`, then, above the cap, the oldest rows by `id`, in batches that each commit.
  - **Peaks:** the event table peaks at 22,000 rows ≈ 4.87 MB, and the alert table at 2,000 rows ≈ 0.65 MB (§C).
- README §5.4 gains both rows when #648 lands. #648's acceptance criteria include a `size-report` (or a local seeded stack) showing the database stays under 350 MB with both tables filled to their caps.

### 6. Heuristics and alerts (#649)

Evaluated **on write**: when the batch writer inserts sign-in events, it runs the checks below for each distinct subject and address in the batch, with indexed range reads on the two composite indexes. No timer, no pinger: a check runs only when someone signs in, which already wakes the instance and the database.

The checks run on the same single writer that drains request-audit rows, so they are **bounded per batch**: at most `ACCESS_ALERT_KEYS_PER_BATCH` (default 32) distinct keys are evaluated per batch (up to 4 indexed reads each, so ≤ 128 reads). Keys over the bound are carried to the next batch, so a spray delays alerts but never backs up the audit queue. #648/#649 measure a 5-per-minute-per-address spray from many addresses against the queue's capacity before #649 merges.

| Heuristic | Setting (default) | Fires when |
|---|---|---|
| H1 account failures | `ACCESS_ALERT_ACCOUNT_FAILURES` (5) in `ACCESS_ALERT_ACCOUNT_WINDOW_MINUTES` (15) | that many failures for one subject key (matches Identity's 5 / 15 min lockout, so it fires with the lockout) |
| H2 address failures | `ACCESS_ALERT_ADDRESS_FAILURES` (10) in `ACCESS_ALERT_ADDRESS_WINDOW_MINUTES` (60), or `ACCESS_ALERT_ADDRESS_ACCOUNTS` (3) distinct subjects | password guessing or spraying from one address |
| H3 several places | `ACCESS_ALERT_TRAVEL_HOURS` (12): more than one country (B2), or, without a country, more than `ACCESS_ALERT_TRAVEL_ADDRESSES` (3) addresses | successful sign-ins of one key |
| H4 new user agent | `ACCESS_ALERT_NEW_UA` (`true`) | a successful sign-in with a `ua_family` not seen for that key in the retention window (not for the key's first sign-in) |

- All values are whole numbers in documented ranges; an invalid value keeps the default and logs a warning (the README §13.2 convention).
- An alert is a row in `app.access_alert`, the measured shape in §C: `id`, `at`, `last_at`, `kind`, `subject_key` or `address_key`, `hits`, a small `detail` jsonb of counts and countries, and `acknowledged_at`.
  - At most one open alert per kind and key: a repeat inside the window updates `hits` and `last_at` instead of adding a row.
  - Address-keyed alerts can still multiply under a spray from many addresses, so the table has a hard cap, `ACCESS_ALERT_MAX_ROWS` (2,000, 0.65 MB). The purge drops the oldest **acknowledged** alerts first, then the oldest open ones.
- Delivery is the admin **Access monitor** page (#649) with a count badge in the admin menu. No email, webhook or push: those would need an outbound sender or a pinger. Alerts never block a sign-in; Identity's lockout is the enforcement.
- The page shows DB-IP's attribution link ("IP Geolocation by DB-IP", CC BY 4.0) wherever it shows a country.

### 7. Coarse location: B2 (DB-IP Lite country)

- Read with `MaxMind.Db`, memory-mapped, from `GEOIP_COUNTRY_DB_PATH`; absent or unreadable means `null` countries, logged once.
- Delivery to the image is #648's to finalise within these limits: a pinned, checksum-verified monthly file, never fetched at app start or at request time, never committed to git each month (8 MB a month of history), and with a build that works without it (CI and local). The Dockerfile change is a governed `[workflows]` change.

### 8. Privacy notice (wording)

Linked as "Privacy" from the login page footer and the consent banner, and shown on a static `/privacy` route:

> **Privacy.** This demo records how it is used so its owner can improve it and keep accounts safe.
>
> - **Usage statistics (Umami).** Pages you open and features you use are counted without cookies. When you are signed in, they carry a random-looking code that stands for your account. Your name and email are never sent. If your browser sends Do Not Track or Global Privacy Control, nothing is sent.
> - **Google Analytics (only if you choose Allow).** The same page and feature counts, with the same code, your country and your browser type, are sent from our server to Google Analytics. Your IP address is not sent. You can change your choice here at any time.
> - **Sign-in security.** Every sign-in attempt is recorded with the time, the result, the country and browser type it came from, and coded forms of the account and network address. We use this only to spot misuse, such as repeated wrong passwords or one account used from several countries. Records are deleted after 90 days.
> - Country data: IP Geolocation by DB-IP (CC BY 4.0).

The consent banner text: "May we send anonymous usage counts to Google Analytics? They carry a code for your account, never your name or email. [Allow] [Decline] · Privacy".

## Consequences

- **Easier:** Leo sees usage per pseudonymous user in Umami (and GA once consented), and every sign-in attempt, with alerts, without any third-party code on the shared Pages origin. The refresh-token exposure of ADR-0024 is unchanged. Failed-login rows stop holding raw emails.
- **Harder, or accepted:**
  - GA4 through the Measurement Protocol alone is "partial reporting" by Google's own description, and against its stated intent of augmenting gtag. If Leo wants full GA reports, the route is A4: an ADR-0024 revision and a `pages-script-check.mjs` change that Leo and Helms sign, accepting that Google's tag can read the refresh token on every Pages site of the account.
  - The `api_secret` and the key secret are two more Render secrets for Leo to set and rotate (#650).
  - Country data is up to a month old, and an 8 MB file joins the image.
  - **The database margin is nearly spent.** With both new tables at their caps, a post-#630 production database sits at ~348.5 MB of 350 and the next reseed at ~682.5 MB of 700. `app.audit` already grows into the same margin (README §5.4: ~17 MB per 1,000 rows/day over 90 days), and that predates this ADR. Leo's next lever is a budget decision (the README §10 350 MB line, `SEED_CAP_MB`, or `--history-sessions`), not a bigger cap here.
  - **The Umami quota is shared with the blog** (D5): about 46,500 app events a month of the 100K.
  - A key-secret rotation splits every user's history in GA and Umami.
- **Story refinements** (posted as comments on the issues):
  - **#647 (web):** the own Umami sender (A1) instead of the Umami script; GA consent banner + batched events to `POST /api/analytics/ga` (A2) instead of `gtag.js`; config from `/health`'s `analytics`; `AppCsp` `connect-src` + `https://gateway.umami.is`; the `/privacy` route and wording above.
  - **#648 (API):** the key service (Decision 1); `analyticsKey` on `/api/me`; the `/health` `analytics` object; `app.sign_in_event` and its retention; the `app.audit` raw-identifier fix; the Umami and GA forwarders; DB-IP lookup with a null fallback.
  - **#649 (admin):** `app.access_alert`, heuristics H1–H4 on write, the Access monitor page with key → account mapping (and identifier lookup), the badge and the DB-IP attribution.
  - **#650 (Leo):**
    - No new Umami website: set the blog's existing website id as `ANALYTICS_UMAMI_WEBSITE_ID` (D5).
    - Create the app's own GA4 property with one web data stream, and an MP API secret on that stream (D6). Set `ANALYTICS_GA_MEASUREMENT_ID` and `ANALYTICS_GA_API_SECRET` from it.
    - Also `ANALYTICS_KEY_SECRET`, and the monthly DB-IP refresh.
  - **New `[workflows]` story:** the Pages meta CSP `connect-src` addition in `pages.yml`, and the GeoIP file in `deploy/Dockerfile`. Not edited here.
  - **Finding for Leo (blog repo, out of scope):** the blog's hosted Umami script on the shared origin (Decision 3a).
- **Revisit** if Leo wants full GA (A4), if the app gets its own origin (a custom domain, ADR-0024 option 1, which would make A4 cheap), or if sign-ins pass ~1,000 a day (raise the cap or shorten retention against §5.4).

## Implementation (2026-11-12, #649)

What #649 built for Decision 6, and where it adds detail. Nothing here changes a ruling.

- **Table:** `app.access_alert` has `subject_key` and `address_key` as two nullable columns, with a check that exactly one is set, and one partial unique index on `(kind, subject_key, address_key) WHERE acknowledged_at IS NULL` (nulls not distinct). That index holds the "one open alert per kind and key" rule. A repeat is an `UPDATE … WHERE acknowledged_at IS NULL` that raises `hits`; an acknowledged alert is never reopened, and the next hit opens a new one.
- **Windows:** each window ends at the newest event of that key, not at the clock, so a key carried to a later batch is judged on the same events.
- **Reads per key:** H1 is one count. H3 (one read of distinct country and address pairs) and H4 (one `GROUP BY ua_family` with `min(id)`) run only when the key signed in successfully since its last check. H2 is one read per address. That is at most 3 reads per key, under the 4 this decision allows.
- **Backlog bound:** keys over `ACCESS_ALERT_KEYS_PER_BATCH` wait in memory, oldest first. Above 4,096 waiting keys, new ones are dropped and counted, with a warning every 1,000. A spray then costs a bounded amount of memory as well as a bounded number of reads. The backlog is in memory only: a restart or deploy loses the waiting keys, so the bound is a ceiling, not a delivery guarantee (R673-2). A lost key is judged again when its next sign-in event arrives. `AccessAlertSprayTests` measures full 500-event batches of a many-address spray through the writer (R651-4).
- **Cap:** the evaluator trims the table to `ACCESS_ALERT_MAX_ROWS` as soon as it opens an alert. Acknowledged rows go first. Then open rows go in tiers, oldest first within each, so a spray can't evict the alert on a real account (R673-1): address alerts and H1 on identifiers that never matched an account; then H1 on a real account (one of its sign-in events is known); then H3 and H4, which need a successful sign-in. The cap is therefore also the peak, with no early-purge allowance. The sign-in event retention slot purges alerts whose `last_at` is past the window, then trims to the same cap.
- **Size (A-668-4):** sized against the measured 342 MB from #666's deploy. `perf/access-alert-cap.sh` (seed scale 1.0, then both tables at their caps) measures `app.access_alert` at 0.52 MB for 2,000 rows (~270 B a row, under §C's 327 B) and `app.sign_in_event` at 4.70 MB for 22,000. Steady projection: 342 + 4.70 + 0.52 ≈ 347.2 MB ≤ 350.
- **Admin endpoints:** `/api/admin/access-monitor` with `/summary`, `/alerts/{id}/acknowledge`, `/accounts` and `/lookup` (ADR-0021 amendment 2026-11-12). The two resolving endpoints write an `access_lookup` audit row with the admin and the endpoint, and skip the middleware's request row. The lookup takes the email in the body and never writes it anywhere.

## Amendment 1: delivering the DB-IP file in the image (#658)

- **Date:** 2026-11-12. **Scope:** §7 delivery, attribution and the monthly refresh. Decided with Leo via the coordinator on #658 (option A plus fail-soft availability).

### What we measured

- **DB-IP keeps two months.** On 2026-11-12, `dbip-country-lite-2026-11.mmdb.gz` and `-2026-10` downloaded; `-2026-09` and `-2026-08` returned **HTTP 404**. A pinned DB-IP URL therefore stops resolving on the 1st of the second month after its release.
- **Size.** 2026-11: 4,205,904 bytes gzipped (SHA-256 `75fe4300…cf9758`), 8,515,063 bytes as MMDB (the "8.1 MB" in Options B2 is the MMDB). Built locally with the classic builder, image size as stored: `main` 99,059,762 bytes; this change without the build arg 99,059,503 (only an empty `geoip/` directory); with `dbip` 103,298,843 (+4.24 MB; +8.5 MB unpacked on disk).
- **Classic builder.** The legacy builder (local compose without buildx) ignores `ADD --checksum` (a wrong checksum built) and runs stages the target doesn't use, so neither `ADD --checksum` nor a skipped stage is enough on its own.
- **The file works with the reader.** The real 2026-11 file through `CountryLookup`: 8.8.8.8 → US, 1.1.1.1 → AU, 81.2.69.160 → GB, an IPv6 address → DE, 10.0.0.1 → null.

### Decision

- **Pin:** `deploy/geoip/dbip-country-lite.sha256`, one line in `sha256sum` format: the SHA-256 of the `.gz` and the file name, which carries the month. The URL is `https://download.db-ip.com/free/<that file name>`. Nothing else holds the month.
- **Build:** a `geoip` stage in `deploy/Dockerfile`, from a `node-base` stage that holds the `node:22-alpine` digest once for it and the web stage (ADR-0032; `ci-image-pins.test.mjs` now treats a `FROM` that names an earlier stage as a stage, not an image). The build arg `GEOIP_COUNTRY_DB` defaults to `skip`: no network, and an empty `/app/geoip/`. With `dbip`, `deploy/geoip/download.mjs` downloads the pinned file, `sha256sum -c` checks it (on both builders), and it is unpacked to `/app/geoip/dbip-country-lite.mmdb` (mode 0644) with a `NOTICE` beside it.
  - **Availability is fail-soft.** A 404, another non-2xx, a network error, a timeout (120 s) or an empty body builds the image **without** the file, with `WARNING: GeoIP: the pinned DB-IP release YYYY-MM is not available …` in the build log. The app then records null countries, as without the file (§7).
  - **Integrity is fail-closed.** A checksum mismatch, or a pin line that doesn't name a `dbip-country-lite-YYYY-MM.mmdb.gz` file, fails the build.
- **Who turns it on:** `render.yaml` sets `GEOIP_COUNTRY_DB=dbip`, and Render passes a Docker service's env vars to the build as build args. CI, compose and local builds keep the default, so they never contact DB-IP. To build one locally, run `docker build -f deploy/Dockerfile --build-arg GEOIP_COUNTRY_DB=dbip .`.
- **Runtime:** `deploy/start.sh` sets `GEOIP_COUNTRY_DB_PATH` to the baked file only when the file exists and the variable is unset. The app never fetches the file; nothing at start or at request time touches the network for it.
- **Not in git:** `.gitignore` ignores `*.mmdb` and `*.mmdb.gz`. Each month changes one line of the pin file, not 8 MB of history.
- **Rejected:** `ADD --checksum` alone (ignored by the classic builder, and a 404 fails the build, which turns every deploy red once the pin goes stale); a GitHub release mirror (never goes stale, but adds a monthly manual upload that agents can't do); a scheduled CI check for staleness (CI never calls live sources, ADR-0030).

### Attribution (CC BY 4.0)

DB-IP's licence requires "IP Geolocation by DB-IP", linked to DB-IP.com, where results are displayed or used:

- **`/privacy`** shows "Country data: IP Geolocation by DB-IP (CC BY 4.0)" with the link (§8; shipped by #647).
- **The Access monitor** shows the link wherever a country appears (§6; #649 owns it).
- **The image** carries `/app/geoip/NOTICE` beside the file: the source, the release month, the licence and its URL.

### Monthly refresh (#650)

DB-IP publishes on the 1st. The bump is a small governed `[workflows]` PR (one line in `deploy/geoip/dbip-country-lite.sha256`), raised by an agent when Leo's #650 monthly step asks for it. The new `.gz`'s SHA-256 is taken from a local build with `--build-arg GEOIP_COUNTRY_DB=dbip`, never from a value DB-IP serves alongside it. **Deadline:** the end of the month after the pinned release. After that, builds still pass but ship without countries, and the build log says which month to bump. Runbook: README §13.2.

### Consequences

- Countries are up to about two months old in the worst case (a missed bump), and missing until the bump lands if one is missed for longer. That is the fail-soft trade: a stale pin never blocks a deploy.
- BuildKit caches the `RUN` step by its text and the pin file, so a build that came out without the file because of a network blip stays without it until the pin changes or Render builds without cache. The pin changes every month anyway. Recovery without a bump: Render's "Clear build cache & deploy", run by Leo or Tech Coordinator (README §13.2). Failing the build on everything but a 404 would avoid the cached miss, but it would make a DB-IP outage block deploys, so it was not chosen (R679-2).
- `deploy/geoip/download.test.mjs` covers the download script with a stubbed fetch (96.5% lines, 85% branches) and runs in the `gate-tests` job at ≥80% line and branch (R679-1).

## Amendment 2: the SPA reads the runtime configuration from `/api/health` (#689)

Decision §2 puts the `analytics` object on `GET /health`, which "the login page already calls". Since #689 the SPA calls `GET /api/health` instead: the same handler and body, `analytics` included, on a path Brave Shields doesn't block from the Pages origin. It keeps `/health`'s exposure (anonymous, no database, no rate limit, answers in maintenance mode). `/health` still carries `analytics` for any other reader. ADR-0024's amendment of the same date has the detail.
