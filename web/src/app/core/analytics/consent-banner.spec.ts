import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../auth.service';
import { HealthService } from '../health.service';
import { ANALYTICS_ENV } from './analytics.service';
import { ConsentBanner } from './consent-banner';
import { CONSENT_KEY } from './consent.store';

async function render() {
  TestBed.configureTestingModule({
    imports: [ConsentBanner],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
      {
        provide: ANALYTICS_ENV,
        useValue: {
          location: { hostname: 'localhost', pathname: '/', origin: 'http://localhost', search: '' },
          baseUri: 'http://localhost/', referrer: '', navigator: { doNotTrack: null, language: 'en' }, screen: '1x1',
          fetch: vi.fn(), sessionStorage: null,
        },
      },
    ],
  });
  TestBed.inject(AuthService).me.set({ email: 'a@b.c', roles: ['viewer'], expiresAt: '2030-01-01' });
  TestBed.inject(HealthService).analytics.set({ umamiWebsiteId: null, gaEnabled: true });
  const fixture = TestBed.createComponent(ConsentBanner);
  await fixture.whenStable();
  const el = fixture.nativeElement as HTMLElement;
  return { fixture, q: (id: string) => el.querySelector<HTMLElement>(`[data-testid=${id}]`) };
}

describe('ConsentBanner (ADR-0034 §8)', () => {
  beforeEach(() => localStorage.clear());

  it('asks with the ADR wording, equal Allow and Decline buttons and a Privacy link', async () => {
    const { q } = await render();
    expect(q('consent-banner')?.textContent).toContain('May we send anonymous usage counts to Google Analytics?');
    expect(q('consent-banner')?.textContent).toContain('never your name or email');
    expect(q('consent-allow')?.tagName).toBe('BUTTON');
    expect(q('consent-decline')?.tagName).toBe('BUTTON');
    expect(q('consent-allow')?.className).toBe(q('consent-decline')?.className);
    expect(q('consent-privacy')?.getAttribute('href')).toBe('/privacy');
  });

  it.each([['consent-allow', 'granted'], ['consent-decline', 'denied']])('%s stores %s and hides the banner', async (button, stored) => {
    const { fixture, q } = await render();
    q(button)!.click();
    await fixture.whenStable();
    expect(localStorage.getItem(CONSENT_KEY)).toBe(stored);
    expect(q('consent-banner')).toBeNull();
  });
});
