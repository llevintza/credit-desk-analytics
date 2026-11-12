import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService } from '../auth.service';
import { HealthService } from '../health.service';
import { ANALYTICS_OFF, AnalyticsConfig } from './analytics.model';
import { ANALYTICS_ENV, AnalyticsEnv, AnalyticsService } from './analytics.service';
import { CONSENT_KEY } from './consent.store';
import { GA_FLUSH_MS, GA_RELAY_URL, GaBatch } from './ga';
import { UMAMI_SEND_URL } from './umami';

@Component({ template: '' })
class Page {}

const ID = '3f9a2c10-1b2c-4d5e-8f90-a1b2c3d4e5f6';
/** A stand-in pseudonymous key: 16 hex characters, built at run time (low entropy, so never mistaken for a secret). */
const PSEUDONYM_FIXTURE = '0a'.repeat(8);
const ON: AnalyticsConfig = { umamiWebsiteId: ID, gaEnabled: true };
const me = { email: 'someone@example.com', roles: ['viewer'], expiresAt: '2030-01-01', analyticsKey: PSEUDONYM_FIXTURE };

function setup(env: Partial<AnalyticsEnv> = {}) {
  const fetcher = vi.fn().mockResolvedValue(new Response(null, { status: 200 }));
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([
        { path: 'login', component: Page, title: 'Sign in · Credit Desk Analytics' },
        { path: 'deals/:id', component: Page, title: 'Deals · Credit Desk Analytics' },
        { path: 'positions', component: Page, title: 'Positions · Credit Desk Analytics' },
      ]),
      {
        provide: ANALYTICS_ENV,
        useValue: {
          location: { hostname: 'llevintza.github.io', pathname: '/credit-desk-analytics/', origin: 'https://llevintza.github.io', search: '?utm_source=mail' },
          baseUri: 'https://llevintza.github.io/credit-desk-analytics/',
          referrer: 'https://news.example.org/post',
          navigator: { doNotTrack: null, language: 'en-US' },
          screen: '1600x900',
          fetch: fetcher as unknown as typeof fetch,
          sessionStorage: null,
          ...env,
        } satisfies AnalyticsEnv,
      },
    ],
  });
  const analytics = TestBed.inject(AnalyticsService);
  const auth = TestBed.inject(AuthService);
  const health = TestBed.inject(HealthService);
  const http = TestBed.inject(HttpTestingController);
  const router = TestBed.inject(Router);
  const umami = () => fetcher.mock.calls.map(([url, init]) => {
    expect(url).toBe(UMAMI_SEND_URL);
    return (JSON.parse((init as RequestInit).body as string) as { payload: Record<string, unknown> }).payload;
  });
  const configure = (c: AnalyticsConfig) => {
    health.analytics.set(c);
    TestBed.tick();
  };
  return { analytics, auth, health, http, router, fetcher, umami, configure };
}

describe('AnalyticsService (ADR-0034 §2)', () => {
  beforeEach(() => localStorage.clear());
  afterEach(() => {
    TestBed.inject(HttpTestingController, null)?.verify();
    vi.useRealTimers();
  });

  it('sends nothing with no ids configured (local, CI)', async () => {
    const { analytics, auth, router, configure, fetcher, http } = setup();
    auth.me.set(me);
    configure(ANALYTICS_OFF);
    await router.navigateByUrl('/positions');
    analytics.track('cda-export-csv');
    analytics.flush();
    expect(fetcher).not.toHaveBeenCalled();
    http.expectNone(GA_RELAY_URL);
    expect(analytics.bannerVisible()).toBe(false);
  });

  it('holds hits until /health answers, then sends a page view per route pattern with the cda tag', async () => {
    const { router, configure, umami } = setup();
    await router.navigateByUrl('/deals/42?filter=secret');
    expect(umami()).toEqual([]); // waiting for the config
    configure(ON);
    await router.navigateByUrl('/deals/43'); // same pattern: no second page view
    await router.navigateByUrl('/positions');
    expect(umami()).toEqual([
      { website: ID, hostname: 'llevintza.github.io', url: '/credit-desk-analytics/deals/:id', title: 'Deals · Credit Desk Analytics', language: 'en-US', screen: '1600x900', tag: 'cda' },
      expect.objectContaining({ url: '/credit-desk-analytics/positions', tag: 'cda' }),
    ]);
    expect(JSON.stringify(umami())).not.toContain('42');
  });

  it('carries the pseudonymous key once signed in, never the email, and drops it on sign-out', async () => {
    const { analytics, auth, router, configure, umami } = setup();
    configure(ON);
    await router.navigateByUrl('/login');
    auth.me.set(me);
    analytics.track('cda-login');
    auth.me.set(null);
    analytics.track('cda-logout');
    const [pv, login, logout] = umami();
    expect(pv['id']).toBeUndefined();
    expect(login).toMatchObject({ name: 'cda-login', id: PSEUDONYM_FIXTURE, url: '/credit-desk-analytics/login' });
    expect(logout['id']).toBeUndefined();
    expect(JSON.stringify(umami())).not.toContain('example.com');
  });

  it('sends no Umami hit from another host (the blog, localhost)', async () => {
    const { router, configure, fetcher } = setup({ location: { hostname: 'localhost', pathname: '/', origin: 'http://localhost', search: '' } });
    configure(ON);
    await router.navigateByUrl('/positions');
    expect(fetcher).not.toHaveBeenCalled();
  });

  it.each([
    ['Do-Not-Track', { doNotTrack: '1', language: 'en' }],
    ['GPC', { doNotTrack: null, language: 'en', globalPrivacyControl: true }],
  ])('sends nothing and shows no banner with %s', async (_, navigator) => {
    const { analytics, auth, router, configure, fetcher, http } = setup({ navigator });
    auth.me.set(me);
    configure(ON);
    await router.navigateByUrl('/positions');
    analytics.track('cda-login');
    analytics.flush();
    expect(fetcher).not.toHaveBeenCalled();
    http.expectNone(GA_RELAY_URL);
    expect(analytics.bannerVisible()).toBe(false);
    expect(analytics.optedOut).toBe(true);
  });

  it('shows the banner to signed-in users only, and sends nothing to GA before Allow', async () => {
    const { analytics, auth, router, configure, http } = setup();
    configure(ON);
    expect(analytics.bannerVisible()).toBe(false); // signed out
    auth.me.set(me);
    expect(analytics.bannerVisible()).toBe(true);
    await router.navigateByUrl('/positions');
    analytics.track('cda-export-csv');
    analytics.flush();
    http.expectNone(GA_RELAY_URL);

    analytics.setConsent('granted');
    expect(analytics.bannerVisible()).toBe(false);
    expect(localStorage.getItem(CONSENT_KEY)).toBe('granted');
    analytics.track('cda-export-csv', { rows: 3, filtered: true });
    analytics.flush();
    const batch = http.expectOne(GA_RELAY_URL).request.body as GaBatch;
    // Allow counts the current page; the export before Allow is not there.
    expect(batch.events.map((e) => e.name)).toEqual(['page_view', 'export_csv']);
    expect(batch.events[0].params).toMatchObject({
      page_location: 'https://llevintza.github.io/credit-desk-analytics/positions',
      page_title: 'Positions · Credit Desk Analytics',
      page_referrer: 'https://news.example.org',
      utm_source: 'mail',
    });
    expect(batch.events[1].params).toMatchObject({ rows: 3, filtered: 'true' });
    expect(batch.client_id).toMatch(/^\d+\.\d+$/);
    expect(JSON.stringify(batch)).not.toContain('example.com"');
  });

  it('sends GA batches on the 30 s timer and swallows relay errors', async () => {
    vi.useFakeTimers();
    localStorage.setItem(CONSENT_KEY, 'granted');
    const { analytics, auth, router, configure, http } = setup();
    auth.me.set(me);
    configure(ON);
    await router.navigateByUrl('/positions');
    analytics.track('cda-preset-saved');
    http.expectNone(GA_RELAY_URL);
    vi.advanceTimersByTime(GA_FLUSH_MS);
    http.expectOne(GA_RELAY_URL).flush(null, { status: 404, statusText: 'Not Found' }); // #648 not deployed yet
  });

  it('flushes on page hide, and Decline drops the queue', async () => {
    localStorage.setItem(CONSENT_KEY, 'granted');
    const { analytics, auth, router, configure, http } = setup();
    auth.me.set(me);
    configure(ON);
    await router.navigateByUrl('/positions');
    window.dispatchEvent(new Event('pagehide'));
    expect(http.expectOne(GA_RELAY_URL).request.keepalive).toBe(true);

    analytics.track('cda-export-csv');
    analytics.setConsent('denied');
    TestBed.tick();
    analytics.flush();
    http.expectNone(GA_RELAY_URL);
  });

  it('flushes when the tab is hidden', async () => {
    localStorage.setItem(CONSENT_KEY, 'granted');
    const { auth, router, configure, http } = setup();
    auth.me.set(me);
    configure(ON);
    await router.navigateByUrl('/positions');
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    try {
      document.dispatchEvent(new Event('visibilitychange'));
      http.expectOne(GA_RELAY_URL).flush(null);
    } finally {
      Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true });
    }
  });

  it('never posts a GA batch once signed out', async () => {
    localStorage.setItem(CONSENT_KEY, 'granted');
    const { analytics, auth, router, configure, http } = setup();
    auth.me.set(me);
    configure(ON);
    await router.navigateByUrl('/positions');
    analytics.track('cda-logout');
    auth.me.set(null); // before the effect that clears the queue has run: the send itself refuses
    analytics.flush();
    http.expectNone(GA_RELAY_URL);
  });

  it('reads the real page by default, with blocked sessionStorage treated as none', () => {
    vi.spyOn(window, 'sessionStorage', 'get').mockImplementation(() => { throw new Error('blocked'); });
    try {
      const env = TestBed.inject(ANALYTICS_ENV);
      expect(env.sessionStorage).toBeNull();
      expect(env.location.hostname).toBe(window.location.hostname);
      expect(env.screen).toMatch(/^\d+x\d+$/);
    } finally {
      vi.restoreAllMocks();
    }
  });

  it('keeps at most 20 hits waiting for /health', async () => {
    const { analytics, configure, fetcher } = setup();
    for (let i = 0; i < 30; i++) analytics.track('cda-export-csv');
    configure(ON);
    expect(fetcher).toHaveBeenCalledTimes(20);
  });
});
