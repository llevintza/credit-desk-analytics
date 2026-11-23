import {
  ConsoleInstrumentation,
  ErrorsInstrumentation,
  InternalLoggerLevel,
  LogLevel,
  ViewInstrumentation,
  WebVitalsInstrumentation,
  initializeFaro,
} from '@grafana/faro-web-sdk';
import { TracingInstrumentation } from '@grafana/faro-web-tracing';
import { W3CTraceContextPropagator } from '@opentelemetry/core';
import { RumItem, RumSettings, newSessionId, scrubItem } from './rum.model';

/** What the app keeps of the SDK: the view (route template) setter. */
export interface RumHandle {
  setView(name: string): void;
}

export interface FaroStart {
  settings: RumSettings;
  /** The only URLs that get `traceparent` (the API origin, `propagationTargets`). */
  propagateTo: RegExp[];
  /** The current page as origin + base + route template, read when each item is sent. */
  pageUrl: () => string;
}

/**
 * Starts Faro with the privacy defaults of #697. Loaded lazily (a chunk of its own), and only when a collector is
 * configured, so a build without one never downloads the SDK.
 *
 * - Instrumentations are listed, not the defaults: errors, console errors, Web Vitals, views, and fetch/XHR traces.
 *   Left out: session tracking (it keeps the session id in sessionStorage), performance (it writes a navigation id to
 *   sessionStorage and reports every resource URL), user actions and frustration signals (they read the clicked
 *   element), CSP reports. Session replay is not in this SDK at all.
 * - The session is ours: a random id in memory, so no cookie and no storage key exists, and a reload starts afresh.
 * - W3C trace context only (no `baggage`), and only to `propagateTo`.
 * - Every item goes through `scrubItem` on its way out.
 */
export function startFaro(
  start: FaroStart,
  init: typeof initializeFaro = initializeFaro,
): RumHandle {
  const faro = init({
    url: start.settings.url,
    app: { name: start.settings.app, namespace: 'levisoft' },
    instrumentations: [
      new ErrorsInstrumentation(),
      new ConsoleInstrumentation(),
      new WebVitalsInstrumentation(),
      new ViewInstrumentation(),
      new TracingInstrumentation({
        propagator: new W3CTraceContextPropagator(),
        instrumentationOptions: { propagateTraceHeaderCorsUrls: start.propagateTo },
      }),
    ],
    // console.error only: the other levels are the app's own diagnostics.
    consoleInstrumentation: {
      disabledLevels: [LogLevel.TRACE, LogLevel.DEBUG, LogLevel.LOG, LogLevel.INFO, LogLevel.WARN],
      consoleErrorAsLog: true,
    },
    sessionTracking: { enabled: false },
    webVitalsInstrumentation: { trackAttributionSources: false },
    trackResources: false,
    preventGlobalExposure: true,
    // A blocked or unreachable collector is the visitor's business: no console errors from the SDK itself (the browser
    // still logs the failed request), as the app's other senders drop failures silently.
    internalLoggerLevel: InternalLoggerLevel.OFF,
    beforeSend: (item) => scrubItem(item as RumItem, start.pageUrl()) as typeof item,
  });
  // The tracer samples a session only when this flag is "true"; the scrubber drops it from what is sent.
  faro.api.setSession({ id: newSessionId(), attributes: { isSampled: 'true' } });
  return { setView: (name) => faro.api.setView({ name }) };
}
