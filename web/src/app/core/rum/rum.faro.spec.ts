import { InternalLoggerLevel, type BrowserConfig, type Faro, type TransportItem } from '@grafana/faro-web-sdk';
import { W3CTraceContextPropagator } from '@opentelemetry/core';
import { startFaro } from './rum.faro';
import { propagationTargets } from './rum.model';

const API = 'https://api.example.test';

function fakeInit() {
  const calls: { config?: BrowserConfig; sessions: unknown[]; views: unknown[] } = {
    sessions: [],
    views: [],
  };
  const init = ((config: BrowserConfig) => {
    calls.config = config;
    return {
      api: {
        setSession: (s: unknown) => calls.sessions.push(s),
        setView: (v: unknown) => calls.views.push(v),
      },
    } as unknown as Faro;
  }) as unknown as typeof import('@grafana/faro-web-sdk').initializeFaro;
  return { init, calls };
}

describe('startFaro (#697)', () => {
  const settings = {
    url: 'https://collector.example.test/collect/k',
    origin: 'https://collector.example.test',
    app: 'a.b',
  };
  const propagateTo = propagationTargets(API, 'https://pages.example.test');

  function start() {
    const f = fakeInit();
    const handle = startFaro(
      { settings, propagateTo, pageUrl: () => 'https://pages.example.test/app/deals' },
      f.init,
    );
    return { ...f, handle, config: f.calls.config! };
  }

  it('sends to the configured collector under the app name', () => {
    const { config } = start();
    expect(config.url).toBe(settings.url);
    expect(config.app).toEqual({ name: 'a.b', namespace: 'levisoft' });
  });

  it('lists only errors, console, Web Vitals, views and tracing: no session storage, performance or user actions', () => {
    const { config } = start();
    expect(config.instrumentations!.map((i) => i.name)).toEqual([
      '@grafana/faro-web-sdk:instrumentation-errors',
      '@grafana/faro-web-sdk:instrumentation-console',
      '@grafana/faro-web-sdk:instrumentation-web-vitals',
      '@grafana/faro-web-sdk:instrumentation-view',
      '@grafana/faro-web-tracing',
    ]);
    expect(config.sessionTracking).toEqual({ enabled: false });
    expect(config.trackResources).toBe(false);
    expect(config.webVitalsInstrumentation).toEqual({ trackAttributionSources: false });
    expect(config.preventGlobalExposure).toBe(true);
    expect(config.internalLoggerLevel).toBe(InternalLoggerLevel.OFF); // a blocked collector logs nothing of ours
    expect(config.consoleInstrumentation?.disabledLevels).toHaveLength(5); // all but error
    expect(config.consoleInstrumentation?.disabledLevels).not.toContain('error');
  });

  it('propagates W3C trace context only (no baggage) and only to the API origin', () => {
    const { config } = start();
    const tracing = config.instrumentations!.at(-1) as unknown as {
      options: {
        propagator: unknown;
        instrumentationOptions: { propagateTraceHeaderCorsUrls: RegExp[] };
      };
    };
    expect(tracing.options.propagator).toBeInstanceOf(W3CTraceContextPropagator);
    expect((tracing.options.propagator as W3CTraceContextPropagator).fields()).toEqual([
      'traceparent',
      'tracestate',
    ]);
    expect(tracing.options.instrumentationOptions.propagateTraceHeaderCorsUrls).toBe(propagateTo);
  });

  it('scrubs every item on its way out, with the page URL as the route template', () => {
    const { config } = start();
    const item = {
      type: 'log',
      payload: { message: 'failed for a@b.test at /api/deals/42?x=1' },
      meta: { page: { url: 'https://pages.example.test/app/deals?id=42' } },
    } as unknown as TransportItem;
    const out = config.beforeSend!(item) as unknown as {
      payload: { message: string };
      meta: { page: { url: string } };
    };
    expect(out.payload.message).toBe('failed for [email] at /api/deals/:id');
    expect(out.meta.page.url).toBe('https://pages.example.test/app/deals');
  });

  it('starts an in-memory session the tracer samples, and forwards views', () => {
    const { calls, handle } = start();
    expect(calls.sessions).toHaveLength(1);
    const s = calls.sessions[0] as { id: string; attributes: Record<string, string> };
    expect(s.id).toMatch(/^[0-9a-f]{32}$/);
    expect(s.attributes).toEqual({ isSampled: 'true' });
    handle.setView('/deals');
    expect(calls.views).toEqual([{ name: '/deals' }]);
  });
});
