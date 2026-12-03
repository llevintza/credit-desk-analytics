# Frontend RUM for static sites (reusable pattern)

How a static frontend (GitHub Pages, an S3 bucket website, an Azure Blob static website, or any CDN in front of one) sends browser telemetry to the same OpenTelemetry backend as the API, with privacy on by default. Credit Desk is the reference implementation (#697): `web/src/app/core/rum/`. The backend and SDK choice is [ADR-0037](../adr/0037-observability-otel-backend.md): Grafana Cloud Free with Frontend Observability, through the Grafana Faro Web SDK (OpenTelemetry-based). See its "Frontend (#697)" section for packages, sampling and bundle size.

A static host has no server logs. Everything below runs in the visitor's browser and posts to a collector.

## 1. What is collected

| Signal | Faro instrumentation | Notes |
|---|---|---|
| JS errors (uncaught, unhandled rejections) | `ErrorsInstrumentation` | message and stack frames, scrubbed |
| Console errors | `ConsoleInstrumentation` | `console.error` only; other levels disabled |
| Web Vitals: LCP, INP, CLS (also FCP, TTFB) | `WebVitalsInstrumentation` | attribution sources off (they carry URLs and DOM ids) |
| Route changes as views | `ViewInstrumentation` + `faro.api.setView({ name })` | the route **template** (`/deals/:id`), never the concrete path |
| fetch/XHR timings | `TracingInstrumentation` (`@grafana/faro-web-tracing`) | one span per call; `traceparent` only to your own API |

Left out on purpose: session tracking (it keeps the session id in `sessionStorage`; see §4), the performance instrumentation (it writes a navigation id to `sessionStorage` and reports every resource URL), user actions and frustration signals (they read the clicked element), CSP reports, and session replay (not part of the Faro Web SDK; never add it).

## 2. The snippet

Install, pinned (Apache-2.0):

```sh
npm install --save-exact @grafana/faro-web-sdk@2.13.0 @grafana/faro-web-tracing@2.13.0 @opentelemetry/core@<the version faro-web-tracing resolves>
```

Load it lazily and only when a collector URL was built in, so a build without one never downloads the SDK:

```ts
// rum.ts: the app's own code, in the initial bundle (a few hundred bytes)
const COLLECTOR_URL = '<build-time value, "" by default>';
const API_ORIGIN = '<your API origin, or "" when the site has none>';

if (COLLECTOR_URL) {
  import('./rum-faro').then((m) => m.startFaro(COLLECTOR_URL, API_ORIGIN)).catch(() => undefined);
}
```

```ts
// rum-faro.ts: its own chunk
import {
  ConsoleInstrumentation, ErrorsInstrumentation, LogLevel, ViewInstrumentation, WebVitalsInstrumentation,
  initializeFaro,
} from '@grafana/faro-web-sdk';
import { TracingInstrumentation } from '@grafana/faro-web-tracing';
import { W3CTraceContextPropagator } from '@opentelemetry/core';
import { scrubItem, newSessionId, escapeRegExp } from './rum-scrub';

export function startFaro(url: string, apiOrigin: string) {
  const faro = initializeFaro({
    url,
    app: { name: '<service.name>', namespace: '<service.namespace>' },
    instrumentations: [
      new ErrorsInstrumentation(),
      new ConsoleInstrumentation(),
      new WebVitalsInstrumentation(),
      new ViewInstrumentation(),
      new TracingInstrumentation({
        propagator: new W3CTraceContextPropagator(), // traceparent + tracestate; never baggage
        instrumentationOptions: {
          // Anchored: only the API origin itself. [] when the site has no API.
          propagateTraceHeaderCorsUrls: apiOrigin ? [new RegExp(`^${escapeRegExp(apiOrigin)}(?:[/?#]|$)`)] : [],
        },
      }),
    ],
    consoleInstrumentation: {
      disabledLevels: [LogLevel.TRACE, LogLevel.DEBUG, LogLevel.LOG, LogLevel.INFO, LogLevel.WARN],
      consoleErrorAsLog: true,
    },
    sessionTracking: { enabled: false },
    webVitalsInstrumentation: { trackAttributionSources: false },
    trackResources: false,
    preventGlobalExposure: true,
    beforeSend: (item) => scrubItem(item, location.origin + currentRouteTemplate()),
  });
  // In-memory session; the tracer samples only sessions flagged "true", and the scrubber drops the flag.
  faro.api.setSession({ id: newSessionId(), attributes: { isSampled: 'true' } });
  return faro;
}
```

Report each route change as a view, with the template, from the router's navigation-end event: `faro.api.setView({ name: '/deals/:id' })`. A site without a client-side router reports `location.pathname` passed through `scrubUrl`.

The scrubber (`scrubItem`, `scrubUrl`, `scrubText`, `newSessionId`, `escapeRegExp`) is a dependency-free file: copy `web/src/app/core/rum/rum.model.ts` and its spec.

**Same-origin note:** OpenTelemetry's fetch/XHR instrumentation always propagates to the page's own origin. On a static host that is harmless (it serves files, not your API), but don't put a third-party service under your static origin's path.

## 3. Build-time configuration

The collector URL (it carries the Frontend Observability app key in its path; public by design, not a secret) and the app name are build-time values. They stay out of git all the same: the default is empty, so local runs, tests and forks have RUM off.

| Host | Where the value lives | How it reaches the build |
|---|---|---|
| GitHub Pages (Actions) | repository **variables** `RUM_COLLECTOR_URL`, `RUM_APP_NAME` | the workflow passes them as build defines (Angular: `ng build --define 'DESK_RUM_COLLECTOR_URL="…"'`; Vite: `define`; others: an env var read at build) |
| S3 (with or without a CDN in front) | the CI system's non-secret variables | same |
| Azure Blob static website | the pipeline's variables | same |
| A container that also serves the API | the platform's service env var, passed to the Docker build as a build arg (`ARG RUM_COLLECTOR_URL`) and read at runtime for the CSP | build arg + runtime env |

Validate in the build step: https only, scheme + host + optional port + path, nothing else. Fail the build on a malformed value rather than shipping a broken CSP.

## 4. Privacy defaults

| Rule | How |
|---|---|
| No cookies | Faro sets none; check with the browser's storage panel |
| No `localStorage` or `sessionStorage` ids | session tracking and the performance instrumentation off; our own session id lives in memory, so each tab and each reload is a new session |
| No user id, email, name, account or business value in attributes | never call `faro.api.setUser`; never put domain values in `pushEvent`/`pushMeasurement` attributes; the scrubber drops `user*`, `enduser.id`, `client.address` keys and replaces any email-shaped text with `[email]` |
| URLs reduced to route templates | `beforeSend` sets `meta.page.url` to origin + base + template; every other URL (span `http.url`, error messages, stack frames) loses its query string and fragment, and each path segment with a digit or `@` becomes `:id` (file names such as `main-AB12.js` are kept so stack traces still map) |
| No User-Agent | the scrubber drops `browser.userAgent`, `user_agent.original`, `http.user_agent` and `process.runtime.version` (Faro copies the UA there); browser name, version, OS and `mobile` stay |
| Session replay off | not in the SDK; never add the replay package |
| Trace context only to your API | anchored `propagateTraceHeaderCorsUrls`; W3C trace context propagator only, no `baggage` |

Tests to copy: settings are a no-op when unset; the targets match only the API origin (look-alike hosts, other ports and the origin inside another URL's query don't); scrubbing removes emails, query strings, fragments and ids in paths, and drops the listed keys from OTLP attribute arrays.

## 5. CSP

Add the collector **origin** (scheme, host, port; not the path) to `connect-src`, and nothing else. `script-src` stays `'self'`: the SDK is bundled, never loaded from a CDN.

```
connect-src 'self' <API origin> <collector origin>
```

| Host | Where the CSP lives |
|---|---|
| GitHub Pages | a `<meta http-equiv="Content-Security-Policy">` tag written at build time (Pages can't send headers; `frame-ancestors` is ignored in a meta tag) |
| S3 behind a CDN (`<CDN>`) | the CDN's response-headers rule; a bare S3 website endpoint can't add headers, so use the meta tag |
| Azure Blob static website | the CDN's rules (`<CDN>`); the storage endpoint alone can't add headers, so use the meta tag |
| Served by your API | the API's own CSP header, with the origin read from the same `RUM_COLLECTOR_URL` |

The collector must allow your site's origin (CORS): in Frontend Observability that is the app's allowed-origins list. Add each origin the site is served from.

## 6. The API side (when there is one)

- CORS: allow the `traceparent` and `tracestate` request headers from the site's origin. Not `baggage`.
- Tracing: a parent-based sampler that keeps the inbound trace id but makes its own sampling decision (ADR-0037 §5, A-705-1), so a browser can't force or hide a trace.
- The browser span and the API's server span then share one trace id: browser → API → database in one view.

## 7. Ad blockers

Collector hosts are on common filter lists, so a share of RUM is lost. Measure it before acting: count API requests per day (server side, not blockable) against RUM sessions per day. Options:

- **A. Accept the loss** (Credit Desk's choice for now, #697): RUM is a sample, not an audit log.
- **B. Relay through your own origin:** a path on your own API (or on the same site) that forwards the Faro payload to the collector unchanged. Choose a path no generic filter rule matches (avoid `collect`, `beacon`, `track`, `telemetry`, `analytics`, `metrics`, `rum`). Only worth it once the site and API share a site (same registrable domain), because a cross-site relay is still third-party to blockers.

## 8. Optional free-tier relay when there is no API

For a static site with no backend that still wants option B: a serverless function on a free tier, served from the site's own domain, that accepts `POST` from the site's origin only, caps the body size (Faro batches are small; a few hundred KB is plenty), forwards to the collector URL held in the function's environment, and returns `202` without reading or logging the body. Rate-limit it per client address at the edge if the platform allows; a flood otherwise spends the function quota (and with it the relay) until the quota resets. Candidates are any free static host with functions (`<free static host with functions>`) or a free-tier function platform (`<free function platform>`); evaluate quota, cold start and whether the function shares the site's registrable domain before choosing. Point the SDK's `url` at the relay path and the CSP `connect-src` at `'self'` only.

## 9. Checklist for a new site

1. Create the Frontend Observability app (one per site), allow the site's origins, copy its collector URL.
2. Set `RUM_COLLECTOR_URL` and `RUM_APP_NAME` as non-secret build variables.
3. Add the collector origin to `connect-src` (§5).
4. If there is an API: CORS for `traceparent`/`tracestate`, and the propagation target (§2).
5. Copy the scrubber and its tests; run them in CI.
6. Load the site, check the browser's storage panel (no RUM key, no cookie) and the network panel (`traceparent` on API calls only), then find one trace from the browser span to the API and the database in the backend.
