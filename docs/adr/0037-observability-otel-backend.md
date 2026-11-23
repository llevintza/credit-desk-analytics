# ADR-0037: Observability backend and conventions: OpenTelemetry over OTLP push to a managed free tier

- **Status:** Proposed
- **Date:** 2026-11-16
- **Phase / PR:** `feat/696-otel-backend` (#696, epic #691; not a §15 phase)

## Context

The only telemetry today is the API's console log on Render, kept for a short time, with no traces and no metrics. Leo's standing preference (epic #691, item 3) is OpenTelemetry end to end: logs, traces and metrics from every backend, into one free-tier backend with dashboards. This ADR picks that backend and fixes the conventions the API follows. The frontend (#697) and first-party usage metrics (#698) build on it.

The forces:

- **Free tiers only** (root AGENTS.md). The API runs on Render's free plan, which sleeps after about 15 minutes idle. Anything that has to stay up to receive or scrape telemetry would need a paid always-on host.
- **No PII and no secrets leave the process** (README §7.3): emails, names and generated passwords never go into logs, and the GA relay's and GitHub check's URLs carry an API secret or a visitor's GitHub login in the query string.
- **Telemetry must be fully off** in local runs, CI and tests, with no exporter registered and no network calls.
- **Configuration only through the standard SDK variables** `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_HEADERS` and `OTEL_EXPORTER_OTLP_PROTOCOL`, set by Leo in the Render dashboard.
- **Independent of the slice refactor** (ADR-0036, #692–#695): the per-slice handler span is wiring for #694.

## Options considered

1. **Grafana Cloud Free, OTLP push from the SDK.** The API's OTel SDK exports OTLP/HTTP straight to the stack's managed OTLP gateway (metrics into Mimir, logs into Loki, traces into Tempo). No collector and no Prometheus server to run; dashboards in Grafana; Frontend Observability (Faro) for #697.
2. **Honeycomb Free.** Excellent trace exploration; metrics are data points without Grafana-style dashboards.
3. **New Relic Free.** One 100 GB ingest pool for every signal; one full-platform user.
4. **Axiom Personal.** Generous ingest; event-store first, with metrics and dashboards secondary.
5. **Self-hosted** (OTel Collector + Prometheus/Loki/Tempo + Grafana). $0 licence, but it needs an always-on host to receive pushes or to scrape. Render's free plan sleeps, so this is ruled out unless that changes.

## Evaluation

### Free tiers, read from each vendor's own pricing page on 2026-11-16

| | Grafana Cloud Free | Honeycomb Free | New Relic Free | Axiom Personal | Self-hosted |
|---|---|---|---|---|---|
| Source (read 2026-11-16) | https://grafana.com/pricing/ | https://www.honeycomb.io/pricing | https://newrelic.com/pricing | https://axiom.co/pricing | — |
| Metrics | 10k active series per month | up to 100M data points per month | in the 100 GB pool | in the 500 GB/mo loading compute | unlimited, own disk |
| Logs | 50 GB ingested per month | events: up to 20M per month | 100 GB data ingest per month, all data types | 500 GB/mo data loading compute, 25 GB storage | own disk |
| Traces | 50 GB ingested per month | (same 20M events) | (same 100 GB) | (same) | own disk |
| Retention | 14 days for metrics, logs, traces | not stated on the pricing page | "at least 8 days" | 30 days | own choice |
| Users | 3 active Grafana (visualization) users per month | not tied to the free plan on the page | 1 full platform user, unlimited basic users | not stated | own |
| Card needed / expiry | no card; "Always free" | card not stated; "free forever" | no card; "perpetual free tier" | no card; "Permanent" | — |
| OTLP push, no collector | yes: OTLP gateway, the SDK appends `/v1/{signal}` to `OTEL_EXPORTER_OTLP_ENDPOINT` ([docs](https://grafana.com/docs/grafana-cloud/send-data/otlp/send-data-otlp/), read 2026-11-16) | yes ("OpenTelemetry Support") | yes | yes ("OTel" integration) | needs a collector or Prometheus host |
| Dashboards for metrics | Grafana | weak | yes | basic | Grafana |
| Frontend RUM for #697 | Frontend Observability, 50k sessions/month free | no | browser agent | no | Faro receiver to host |
| Always-on host needed | no | no | no | no | **yes** (ruled out) |

**How each page was read (A-705-7), all on 2026-11-16:**

| Page | URL | Route |
|---|---|---|
| Honeycomb pricing | https://www.honeycomb.io/pricing | the web fetch tool |
| New Relic pricing | https://newrelic.com/pricing | the web fetch tool |
| Grafana Cloud pricing | https://grafana.com/pricing/ | the web fetch tool (re-read) |
| Grafana Cloud OTLP setup | https://grafana.com/docs/grafana-cloud/send-data/otlp/send-data-otlp/ | the web fetch tool (re-read) |
| Axiom pricing | https://axiom.co/pricing | the web fetch tool (re-read) |

Every page above was read with the web fetch tool, and nothing in this ADR comes from a shell-side HTTP client. Helms ruled on A-705-7 that an earlier read of the last three rows, made from a container, broke the no-web-from-a-shell rule, so they were read again with the fetch tool on the same day. Every number in the table matched. The re-read added two corrections:

- Grafana's "3 active users per month" is the Grafana Visualization card's limit, not a whole-stack seat count.
- The OTLP page recommends direct SDK export "for non-production observability … or when it isn't possible to deploy an OpenTelemetry Collector distribution", and a collector (Alloy) for production. The decision below accepts that trade-off.

**Over a free limit:** Grafana, New Relic and Axiom state that no card is needed (Honeycomb's page doesn't say), so going over loses data for the rest of the month; it never costs money. New Relic says ingest stops until the next month. That bounds the worst case of a mistake in the budgets below to missing telemetry.

### Series budget (Grafana's binding limit: 10k active series)

A series is one label set of one metric: one per counter or gauge point, and for a histogram one per bucket (with `+Inf`) plus `_sum` and `_count`. The API's `service.instance.id` is per build, not per start (§3), so a cold start on Render does not start a fresh set of series. A deploy does, and for its overlap and the backend's active-series window both builds' series count: up to twice the API's set, briefly, once per deploy.

**Measured.** `TelemetryTests.The_metric_series_fit_the_free_tier_budget` drives a pass over the API through the real pipeline (an in-memory exporter next to OTLP) and counts the exported points: **264 to 276 series** over two runs (276: `Microsoft.AspNetCore.Hosting` 170, `Microsoft.AspNetCore.RateLimiting` 38, `System.Net.Http` 35, `System.Runtime` 31, `Levisoft.CreditDesk` 2; 12 route-status label sets reached × 14 series is most of the hosting count).

**Worst case, by arithmetic** (every route answering every status it can):

| Meter | Instruments and labels | Series |
|---|---|---|
| `Microsoft.AspNetCore.Hosting` | `http.server.request.duration` (11 bounds → 14 series per label set) × label sets: the 204 route-status pairs pinned in `OpenApiResponsesTests`, + a 500 on each of the ~43 operations, + ~10 for the fallbacks and unmatched paths = 257 × 14 | 3,598 |
| | `http.server.active_requests` (method × scheme) | ~10 |
| `Microsoft.AspNetCore.RateLimiting` | lease and queue histograms (default 14 bounds → 17) and counters per policy, 7 policies | ~150 |
| `Microsoft.AspNetCore.Diagnostics` | `aspnetcore.diagnostics.exceptions` per exception type and handler result | ~10 |
| `System.Net.Http` (HttpClient) | request duration (17) × 3 hosts (GitHub API, GitHub web, GA) × ~3 statuses, + connection gauges | ~170 |
| `System.Runtime` | GC, JIT, thread pool, memory, CPU gauges and counters | ~35 |
| `Levisoft.CreditDesk` | logins 6 outcomes + grid queries 3 formats × 2 cache + exports 4 + access requests 21 (action, outcome) | 37 |
| **Total** | | **~4,010 (40% of 10k)** |

The budget for the API is **4,000** series (the test fails above it), which leaves 6,000 for the frontend (#697) and usage metrics (#698). Left out on purpose: `Microsoft.AspNetCore.Routing` and `Kestrel` (they repeat the route and connection labels), and Npgsql's own meter (its pool-name label is the connection string minus the password: the database host and user, which do not belong in a label). The realistic count is lower: most routes only ever answer two or three statuses.

### Sampling ratio

`OTEL_TRACES_SAMPLER_ARG`, default **1** (keep every root trace), behind a parent-based sampler that applies the same ratio to remote parents (§5). Only `/api` requests are traced; `/health` (the platform probe) and `/api/health` (#702, unthrottled; R705-1) never; `/health/db` at 1% of its own traces; static files and the SPA fallback never, because they are anonymous and not rate-limited, so tracing them would let anyone spend the quota.

**Measured span size.** A k6 run against a local API exporting to `perf/otel-overhead.mjs sink`: the sink counted the OTLP/HTTP protobuf bodies the API sent while `perf/positions.js` ran (one user, MISS and HIT scenarios, every request traced):

| Run | Requests | `/v1/traces` bytes | Bytes per request | `/v1/logs` | `/v1/metrics` |
|---|---:|---:|---:|---:|---:|
| head-on-1 (cold cache, more MISS work) | 21,326 | 25,585,705 | 1,200 | 2,681 B in 2 batches | 11,486 B in 1 export |
| head-on-2 (warm) | 44,771 | 41,353,716 | 924 | 2,681 B in 2 batches | 11,413 B in 1 export |

A request is its server span plus its Npgsql spans (none on a cache hit).

**Arithmetic.** 50 GB a month at the measured worst 1.2 KB per traced request is about **41.7 million** traced requests a month, about **16** requests a second around the clock. The API's own limits cap a single account at 60 requests a minute and logins at 5 a minute per address. A demo at that scale is two to three orders of magnitude below it, so the default keeps every trace. If a month ever approaches the limit, lowering `OTEL_TRACES_SAMPLER_ARG` (for example to 0.25) is a dashboard change with no release.

### Overhead (local, telemetry off vs on)

| | main (`cd74aa5`) | this PR, telemetry off | this PR, telemetry on (local sink) |
|---|---:|---:|---:|
| `dotnet publish` output without `wwwroot` (= image layer growth, uncompressed) | 11,608 KB | 12,692 KB (**+1,084 KB**: nine OpenTelemetry/Npgsql.OpenTelemetry DLLs and `System.Diagnostics.DiagnosticSource.dll`) | same |
| Start to first `/health` 200, median of 9 (run 1 / run 2) | 390 / 279 ms | 358 / 300 ms | 345 / 342 ms |
| min–max (run 2) | 270–345 ms | 273–320 ms | 327–406 ms |
| Exported per start (logs + metrics) | — | nothing | 5.4 KB logs, 6.2 KB metrics |

Telemetry off costs nothing measurable at start (the run-to-run spread is larger than the difference); on, it adds about 40–60 ms to a cold start, against the 30–60 s the free plan's wake-up already takes.

```
node perf/otel-overhead.mjs startup --dll <main publish>/Desk.Api.dll --runs 9
node perf/otel-overhead.mjs startup --dll <PR publish>/Desk.Api.dll --runs 9
node perf/otel-overhead.mjs startup --dll <PR publish>/Desk.Api.dll --runs 9 --otlp
du -sk <main publish> <PR publish>    # wwwroot removed from both
```

**k6 budgets with telemetry off** (README §10: p95 ≤ 150 ms MISS, ≤ 15 ms HIT): the CI `budgets` run (`perf/positions.js`, 1 VU, 30 s per scenario) on a local compose stack seeded at `--scale 1.0`, the API from each publish in the `aspnet:10.0` image on the compose network, per-user rate limits raised for the run. Round 1 ran on a cold database right after the seed and is noise (main itself crossed the All-preset MISS threshold, 150.1 ms); round 2 is warm:

| p95, round 2 (warm) | main | this PR, telemetry off | this PR, telemetry on | Budget |
|---|---:|---:|---:|---:|
| MISS, Risk preset, whole book | 20.8 ms | 19.1 ms | 20.9 ms | ≤ 150 ms |
| HIT, Risk preset | 0.9 ms | 0.9 ms | 0.9 ms | ≤ 15 ms |
| MISS, All preset, whole book | 54.2 ms | 52.9 ms | 60.0 ms | ≤ 150 ms |
| checks passed / failed | 90,907 / 0 | 91,292 / 0 | 92,114 / 0 | |

| p95, round 1 (cold, for the record) | main | off | on |
|---|---:|---:|---:|
| MISS Risk / HIT Risk / MISS All | 47.5 / 2.1 / 150.1 ms | 67.2 / 4.2 / 166.2 ms | 57.7 / 3.0 / 90.4 ms |

**No regression with telemetry off.** With it on, every request traced, the All-preset MISS p95 rose by about 6 ms (11%), well inside the budget.

```
docker run --rm -i --network <stack>_default --env-file <k6 vars> -e BASE_URL=http://api:8080 \
  ghcr.io/grafana/k6:2.3.0@sha256:2dd4756e… run --quiet - < perf/positions.js
node perf/otel-overhead.mjs sink --port 4318     # the "on" runs: OTEL_EXPORTER_OTLP_ENDPOINT=http://sink:4318, http/protobuf
```

**How to reproduce:** see the commands under each table above (`perf/otel-overhead.mjs`, `perf/positions.js`), local compose stack only, `SEED=42 --scale 1.0`, Apple silicon laptop, colima; Postgres 17 from `deploy/ci-images/postgres`.

## Decision

**Grafana Cloud Free, with the API's OpenTelemetry SDK pushing OTLP/HTTP straight to the stack's OTLP gateway: no collector, no Prometheus server, nothing scraped and nothing hosted.** That settles the Prometheus push/pull question: push to a managed endpoint.

Grafana's OTLP page recommends a collector (Alloy) for production and lists what direct SDK export gives up: transport reliability, metadata enrichment, and collector-side sampling, redaction and routing. That page names direct export for exactly our case, "when it isn't possible to deploy an OpenTelemetry Collector distribution": Render's free plan sleeps, and there is no always-on host to run one. Each gap is covered in the process or accepted:

- **Sampling:** the ratio sampler and path scope (§5).
- **Redaction:** `SpanScrubber` and `LogRedaction`, which run before export (§5, §6).
- **Enrichment:** the resource attributes (§3).
- **Transport:** the SDK's batching and retry. A batch lost when the instance sleeps or restarts is lost, and missing telemetry is the accepted worst case.

A collector becomes the choice when an always-on host exists (Revisit, below).

### 1. Packages (all stable, pinned)

`OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`, `OpenTelemetry.Instrumentation.AspNetCore`, `OpenTelemetry.Instrumentation.Http` and `OpenTelemetry.Instrumentation.Runtime` at 1.21.0, and `Npgsql.OpenTelemetry` 10.0.3 (matching Npgsql 10.0.3). No AOT or trimming settings exist, and none are added.

| Package | Version | Licence (from its nuspec) |
|---|---|---|
| `OpenTelemetry` (transitive), `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`, `OpenTelemetry.Instrumentation.AspNetCore`, `OpenTelemetry.Instrumentation.Http`, `OpenTelemetry.Instrumentation.Runtime` | 1.21.0 | Apache-2.0 |
| `Npgsql.OpenTelemetry` | 10.0.3 | PostgreSQL |
| `OpenTelemetry.Exporter.InMemory` (tests only) | 1.21.0 | Apache-2.0 |

Dependabot's NuGet updates track them with the other packages.

**Npgsql instrumentation, not EF Core's.** `OpenTelemetry.Instrumentation.EntityFrameworkCore` is still prerelease (1.21.0-beta.1 on 2026-11-16). Npgsql's own `ActivitySource` already traces every command the app sends, through EF Core, Dapper and raw `NpgsqlCommand` alike (the grid, insights and export reads don't go through EF Core at all), so EF Core spans would only add a duplicate parent span per query. Npgsql records the SQL text but never parameter values, and all client input is a parameter (the SQL-safety rule), so no client value reaches a span.

### 2. Configuration

Only the standard variables. `OTEL_EXPORTER_OTLP_ENDPOINT` unset or blank means **off**: `AddDeskTelemetry` registers no tracer, meter or logger provider and no exporter (local, CI, tests; `TelemetryTests.Nothing_is_registered_or_exported_when_the_endpoint_is_unset`). `OTEL_EXPORTER_OTLP_HEADERS` carries the token and `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` matches the gateway. The values live only in the Render dashboard; `render.yaml` is unchanged, because a Blueprint sync keeps dashboard variables the file omits. The sampler ratio uses the spec's own `OTEL_TRACES_SAMPLER_ARG`.

### 3. Resource

`service.name=levisoft.creditdesk.api`, `service.namespace=levisoft`, `service.version` = `APP_VERSION` (the value `/health` reports, `dev` when unset), and `deployment.environment` plus its current semantic-convention name `deployment.environment.name` (the ASP.NET Core environment, lower case: `production`). `service.instance.id` = `levisoft.creditdesk.api-<APP_VERSION>`, **per build, not per start** (A-705-6). A zero-downtime deploy runs the old and new instance side by side for a short time. Each pushes its own series, instead of both writing one series with two independent cumulative counters (counter resets, and out-of-order samples rejected at the gateway). A cold start of the same build keeps its series, whereas the SDK's default random id per start would begin a new set every time the free instance wakes. One instance runs per build; a second one (scaling out) would need a per-instance id.

### 4. Metrics

The standard meters listed in the budget (ASP.NET Core hosting, diagnostics and rate limiting; HttpClient; runtime), the server duration histogram cut to 11 bounds (0.005–10 s; the README §10 budgets sit between 0.1 and 2.5 s), and a `Levisoft.CreditDesk` meter from `IMeterFactory`:

| Counter | Labels (closed sets only) |
|---|---|
| `creditdesk.logins` | `outcome`: success, wrong_password, unknown_account, locked_out, not_allowed, rate_limited |
| `creditdesk.grid.queries` | `format`: json, msgpack, rowjson; `cache`: hit, miss |
| `creditdesk.exports` | `outcome`: completed, user_busy, full, timed_out |
| `creditdesk.access_requests` | `action`: submit, approve, reject; `outcome`: the names the handlers log, anything else `other` |

**Labels are route templates and enum outcomes only, never a user, portfolio, email or request value.** A unit test scans the access-request handlers for outcome literals, so a new outcome must join the allow-list or it is counted as `other`.

**Where this lands under ADR-0036 (A-705-5, for #694/#695).** `DeskMetrics` is one class today because the API has no slices yet. It references feature types (`PositionsEndpoints.Representation`, `AccessMonitorEndpoints.OutcomeName`, `SignInOutcome`), so it must not move into Infrastructure as is: Infrastructure would then reference Features. The split when the slices land:

- **Infrastructure:** `TelemetrySetup`, `TraceScope`, `SpanScrubber`, `LogRedaction`, `ThirdPartyHttp` and the shared meter and `ActivitySource` name `Levisoft.CreditDesk`. Nothing feature-specific.
- **Each bounded context:** its own counter on that meter, created from `IMeterFactory`, with its label mapping (the closed set) kept beside the slice that records it. For example, the grid-query counter lives with the positions query slice, and the access-request counter and its allow-list live with AccessRequests (#694, the pilot).
- The counter names, labels and the series budget above don't change in the move. `TelemetryTests` and the allow-list scan move with their counters.

### 5. Traces

ASP.NET Core (server spans named `METHOD /route/{template}` with `http.route`), HttpClient and Npgsql, behind a parent-based sampler whose root **and remote-parent** decisions are all `TraceIdRatio(OTEL_TRACES_SAMPLER_ARG)`, with the path scope of the evaluation above. **Nothing a caller sends decides what is recorded** (A-705-1): an inbound `traceparent` flag of `-00` does not hide a request from the traces, and `-01` does not force one in past a lowered ratio. The inbound trace id is kept, so a browser trace (#697) joins the API's. Local parents (HttpClient and Npgsql under a server span) follow their parent. A test sends both flags at ratios 1 and 0. Query strings are redacted by both instrumentations (the SDK default since 1.11), so the GA relay's `api_secret` and the GitHub check's `creator=<login>` never reach a span. Exceptions are not recorded on spans.

**Span attributes (A-705-3).** `SpanScrubber`, a processor ahead of the exporter, removes what identifies a visitor or the database login:

| Removed | From | Why |
|---|---|---|
| `user_agent.original` | server spans | a browser fingerprint; ADR-0038 never exports a User-Agent |
| `client.address`, `client.port`, `network.peer.address`, `network.peer.port` | every span | the visitor's address |
| `url.query` | server spans | already `Redacted`; dropped so not even its keys leave |
| the query and fragment of `url.full` | client spans | `https://api.github.com/repos/…/issues`, no `?creator=…` |
| `db.user`, `db.connection_string`, `server.address`, `server.port` | Npgsql spans | the database login and the managed instance's host |

What stays: the route template, method, status, our own host on server spans, the outbound host and path, and `db.query.text`. Every client value is a parameter (the SQL-safety rule), Npgsql never records parameter values, and EF Core inlines only constants from code, so the SQL text carries no visitor data. Tests check all of this: a request with a marked User-Agent finds no such attribute and no marked value in any span, and an approval finds neither the email nor the generated password.

**Propagation (A-705-2).** The SDK's propagator is W3C trace context only: no `baggage` is extracted from a caller or injected anywhere. Outbound calls to third parties carry **no** `traceparent`, `tracestate` or `baggage`: the GA relay and the GitHub client set the runtime's no-output propagator on their handler (`ThirdPartyHttp.WithoutTraceHeaders`). The runtime injects those headers whenever an activity is current, with telemetry on or off, so before this a visitor's `baggage` header reached Google and GitHub. Their client spans are still recorded. No outbound host gets our trace context today. A test captures the raw request headers on a local socket, with a plain client as the control.

**Handler spans (ADR-0036, #694):** the `Levisoft.CreditDesk` `ActivitySource` (`TelemetrySetup.Handlers`) is registered with the tracer now. The slice pipeline or endpoint filter that #694 adds starts one activity per handler on it, with no telemetry change. This PR adds no filter, so it stays independent of #692.

### 6. Logs

`ILogger` goes to the OTLP log exporter through the SDK's logger provider; no new logging library. Trace and span ids are attached by the SDK. The JSON console sink stays for Render. The **template** is exported, never the formatted message, and `LogRedaction` (a processor ahead of the exporter) replaces the value of every attribute named `Email`, `User`, `UserName`, `UserId`, `Admin` or `Login`, and of any string attribute containing `@`, with `[redacted]`. **A logged exception is exported as `RedactedException`** (A-705-4). Its message is the original type's full name and message, and its text is the original's full text (inner exceptions and stack frames included), with every email-shaped token replaced. An Identity or Postgres message such as `Key (lower(email))=(…)` can quote an address. The exporter's `exception.type` then reads `RedactedException`, so the original type leads the message. Today's console logs keep their current content; this ADR does not change what goes to Render. Generated passwords are never logged anywhere (a test approves a demo request with telemetry on and finds neither the password nor the email in any exported span or log).

## Consequences

- Leo gets traces, metrics and logs for the API in Grafana Cloud as soon as the three variables are set; nothing changes until then.
- Telemetry stays off in local runs, CI and tests, so the suites, the budgets and the e2e stack run as before.
- The API depends on six more packages (+1,084 KB in the image, measured above); OpenTelemetry's .NET packages are stable and Dependabot bumps them with the rest.
- A new structured-log key that carries personal data must be added to `LogRedaction.PersonalKeys`, or its value is exported (only values with an `@` are caught without it). Reviewers check new log templates for that.
- The 50 GB trace and log quotas are far above the API's traffic; the series budget is the one to watch, and the test pins it.
- Revisit when: the series count nears 4,000 (drop a histogram's label or bounds), a second instance runs per build (make `service.instance.id` per instance), the free tier changes, or Render becomes always-on (a collector becomes possible).
- **Owner step (Leo):** create the Grafana Cloud stack and an OTLP token (Connections → OpenTelemetry), set `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_HEADERS` and `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` in the Render dashboard, then confirm API traces, metrics and logs in Grafana. Agents never touch production.

## Frontend (#697, 2026-11-23)

The browser half of the decision above: Frontend Observability on the same Grafana Cloud stack, fed by the Grafana Faro Web SDK, which is OpenTelemetry-based. This section records the choices the decision didn't settle. The reusable pattern for other static sites is [`docs/observability/static-sites.md`](../observability/static-sites.md).

### F1. Packages (pinned, all Apache-2.0)

| Package | Version | Why |
|---|---|---|
| `@grafana/faro-web-sdk` | 2.13.0 | errors, console, Web Vitals, views, transport |
| `@grafana/faro-web-tracing` | 2.13.0 | OpenTelemetry fetch/XHR instrumentation, W3C trace context |
| `@opentelemetry/core` | 2.12.1 (the version faro-web-tracing resolves) | the `W3CTraceContextPropagator`, passed explicitly so a changed SDK default can't add `baggage` |

2.13.0, not 2.14.0: 2.14.0 was 13 days old on the day of the choice, and the repo takes a release once it's at least two weeks old. Dependabot's npm updates move them with the rest.

### F2. What runs, and what doesn't

The instrumentations are listed, not taken from `getWebInstrumentations()`: errors, console (`console.error` only), Web Vitals (attribution sources off), views, and tracing. Left out because each stores or reads something the privacy rules forbid: session tracking (a session id in `sessionStorage`), performance (a navigation id in `sessionStorage`, and every resource URL), user actions and frustration signals (the clicked element), CSP reports (blocked URLs). There is no session replay in this SDK. The session is a random id in memory, set once per page load, so a reload or a new tab is a new session; there is no cookie and no storage key (the e2e test checks both).

`beforeSend` runs `scrubItem` on every item: the page URL becomes origin + base + route template; every other URL loses its query and fragment and has each path segment with a digit or `@` replaced by `:id` (file names are kept, so stack frames still map to chunks); email-shaped text becomes `[email]`; and the user, User-Agent and client-address keys are dropped, including the OTLP resource attributes `user_agent.original` and `process.runtime.version`, where the tracing package copies the User-Agent (§5 drops it from the API's spans for the same reason).

### F3. Propagation (A-705-2 in the browser)

`traceparent` and `tracestate` go only to URLs matching `^<API origin>(?:[/?#]|$)`: the API's origin from `API_BASE_URL` on the Pages copy, the page's own origin on the API-served copy. Look-alike hosts, other ports and the origin inside another URL's query don't match (Vitest). OpenTelemetry's fetch instrumentation also always propagates to the page's own origin; on Pages that origin serves files only. No `baggage`. The API's CORS policy allows the two headers, and §5's sampler keeps the inbound trace id while making its own decision, so a browser can't force or hide an API trace. The e2e test confirms a browser trace id reaches the API, and that a third-party request carries no trace header.

### F4. Loading: a lazy chunk, after the first paint

The SDK is a chunk of its own, imported only when the build sets a collector URL. The initializer doesn't wait for it, so RUM never delays the first paint, and a build without a collector (local, tests, CI, forks) never downloads it. The cost: the API calls made at start-up, before the chunk has loaded and patched `fetch`, aren't traced, and an error thrown in that window isn't reported. Web Vitals are unaffected (their observers read buffered entries). The e2e test asserts from the first item at the collector onwards.

| `ng build` (production), Brotli q1 as served (`scripts/bundle-budget.mjs`) and gzip -9 | Initial JS + CSS, br q1 | Initial, gzip | Faro chunk (lazy), br q1 / gzip |
|---|---:|---:|---:|
| main before this change (`4d44a01`) | 131.2 KB | 102.2 KB | — |
| this change, RUM off (no `RUM_COLLECTOR_URL`) | 133.4 KB | 103.9 KB | built, never requested |
| this change, RUM on | 133.4 KB | 103.9 KB | 85.5 KB / 67.6 KB |

The change adds 2.2 KB (Brotli q1) / 1.7 KB (gzip) to the initial download, RUM on or off: the initializer, the scrubber, the router hook, and a chunk graph that splits differently around the new dynamic import. With RUM on, 68 KB gzip more follows after the first paint. README §10's initial budget is 500 KB; the initial download stays at 133.4 KB.

```
cd web && npm run build                                                        # RUM off
cd web && RUM_COLLECTOR_URL=http://localhost:4697/collect npm run build        # RUM on
node ../perf/bundle-gzip.mjs dist/web/browser                                  # gzip -9; Brotli q1 is npm run build's own line
```

### F5. Sampling

Every session is sampled. Frontend Observability's free tier is 50k sessions a month (the free-tier table above); with one session per page load, the demo's traffic is far below that. The Faro SDK pushes logs, events, measurements and traces, not OTLP metrics, so it doesn't draw on the 6,000-series headroom left for the frontend in the series budget. If sessions ever near the quota, the in-memory session's `isSampled` flag is the switch (a random draw per page load); that is a code change, not a setting.

### F6. Configuration

`RUM_COLLECTOR_URL` (the app's collector endpoint, which carries the app key in its path: public by design, not a secret) and `RUM_APP_NAME` (default `levisoft.creditdesk.web`) are build-time values, empty in git. `web/scripts/ng-build.mjs` turns them into `--define`s and fails the build on a malformed URL (https only, or http on a loopback host for the e2e fake). The API reads the same `RUM_COLLECTOR_URL` at start and adds only its origin to `connect-src` (`SecurityHeaders.CollectorOrigin`); unset, the CSP is unchanged. Wiring the variables into the Pages workflow and the Docker build is a governed change, in its own `[workflows]` PR.

### F7. Ad blockers

The collector's host is on common filter lists, so some RUM is lost. **Accepted for now** (issue #697's option A): RUM is a sample. A same-site relay (option B) only helps once the SPA and the API share a site, which ADR-0038's same-site move brings; it becomes a candidate then. Measuring the loss (API requests against RUM sessions per day) needs production traffic, so it is a follow-up for Leo.

### F8. Owner step (Leo)

Create the Frontend Observability app on the stack, allow the SPA's origins (`https://llevintza.github.io` and the Render host), set `RUM_COLLECTOR_URL` and `RUM_APP_NAME` as described in the `[workflows]` PR, and confirm one trace from the browser span to the API and the database in Grafana.
