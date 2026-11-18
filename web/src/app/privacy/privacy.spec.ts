import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../app.routes';
import { ANALYTICS_ENV, AnalyticsEnv } from '../core/analytics/analytics.service';
import { CONSENT_KEY } from '../core/analytics/consent.store';
import { AuthService } from '../core/auth.service';
import { HealthService } from '../core/health.service';
import { Privacy } from './privacy';

function env(navigator: AnalyticsEnv['navigator'] = { doNotTrack: null, language: 'en' }): AnalyticsEnv {
  return {
    location: { hostname: 'localhost', pathname: '/', origin: 'http://localhost', search: '' },
    baseUri: 'http://localhost/', referrer: '', navigator, screen: '1x1', fetch: vi.fn(), sessionStorage: null,
  };
}

async function render(health: object, navigator?: AnalyticsEnv['navigator']) {
  TestBed.configureTestingModule({
    imports: [Privacy],
    providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), { provide: ANALYTICS_ENV, useValue: env(navigator) }],
  });
  const fixture = TestBed.createComponent(Privacy);
  await fixture.whenStable();
  const http = TestBed.inject(HttpTestingController);
  const el = fixture.nativeElement as HTMLElement;
  const q = (id: string) => el.querySelector<HTMLElement>(`[data-testid=${id}]`);
  if (!navigator) expect(q('privacy-choice')?.textContent).toContain('Checking the server');
  http.expectOne('/api/health').flush(health);
  await fixture.whenStable();
  return { fixture, q };
}

describe('Privacy (ADR-0034 §8)', () => {
  beforeEach(() => localStorage.clear());

  it('shows the ADR wording and lets the GA choice be changed', async () => {
    const { fixture, q } = await render({ status: 'ok', version: 'v', analytics: { umamiWebsiteId: null, gaEnabled: true } });
    expect(q('privacy')?.textContent).toContain('This demo records how it is used so its owner can improve it and keep accounts safe.');
    expect(q('privacy')?.textContent).toContain('Records are deleted after 90 days.');
    expect(q('privacy')?.textContent).toContain('IP Geolocation by DB-IP');
    expect(q('privacy-consent')?.textContent).toBe('Not chosen yet');
    q('privacy-allow')!.click();
    await fixture.whenStable();
    expect(q('privacy-consent')?.textContent).toBe('Allowed');
    expect(q('privacy-allow')?.getAttribute('aria-pressed')).toBe('true');
    q('privacy-decline')!.click();
    await fixture.whenStable();
    expect(q('privacy-consent')?.textContent).toBe('Declined');
    expect(localStorage.getItem(CONSENT_KEY)).toBe('denied');
  });

  it('says GA is off when the server has no GA configured', async () => {
    const { q } = await render({ status: 'ok', version: 'v' });
    expect(q('privacy-choice')?.textContent).toContain('Google Analytics is off on this site.');
    expect(q('privacy-allow')).toBeNull();
  });

  it.each(['unreachable', 'blocked'])('says GA is off when the server is %s', async (kind) => {
    TestBed.configureTestingModule({
      imports: [Privacy],
      providers: [
        provideHttpClient(), provideHttpClientTesting(), provideRouter([]), { provide: ANALYTICS_ENV, useValue: env() },
        { provide: HealthService, useValue: { analytics: signal(undefined), state: () => of({ kind }) } },
      ],
    });
    const fixture = TestBed.createComponent(Privacy);
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Google Analytics is off on this site.');
  });

  it('says nothing is sent with Do-Not-Track on', async () => {
    const { q } = await render({ status: 'ok', version: 'v', analytics: { umamiWebsiteId: null, gaEnabled: true } }, { doNotTrack: '1', language: 'en' });
    expect(q('privacy-choice')?.textContent).toContain('Do Not Track or Global Privacy Control, so nothing is sent');
  });

  it('is reachable at /privacy while signed out, without the shell guard', async () => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter(routes), { provide: ANALYTICS_ENV, useValue: env() }],
    });
    const check = vi.spyOn(TestBed.inject(AuthService), 'check');
    const harness = await RouterTestingHarness.create();
    const page = await harness.navigateByUrl('/privacy', Privacy);
    expect(page).toBeInstanceOf(Privacy);
    expect(check).not.toHaveBeenCalled();
  });
});
