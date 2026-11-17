import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { Router, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { HealthService } from '../core/health.service';
import { Login } from './login';
import { AnalyticsService } from '../core/analytics/analytics.service';

async function render() {
  TestBed.configureTestingModule({ imports: [Login], providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])] });
  const fixture = TestBed.createComponent(Login);
  await fixture.whenStable();
  const el = fixture.nativeElement as HTMLElement;
  const http = TestBed.inject(HttpTestingController);
  return { fixture, el, http, q: (id: string) => el.querySelector(`[data-testid=${id}]`) };
}

async function submit(fixture: { whenStable: () => Promise<unknown> }, el: HTMLElement, email: string, password: string) {
  (el.querySelector('[data-testid=email]') as HTMLInputElement).value = email;
  (el.querySelector('[data-testid=password]') as HTMLInputElement).value = password;
  el.querySelector('form')!.dispatchEvent(new Event('submit'));
  await fixture.whenStable();
}

describe('Login', () => {
  afterEach(() => vi.useRealTimers());

  it('shows "Waking the server…" with progress until /health answers', async () => {
    const { fixture, http, q } = await render();
    expect(q('waking')?.textContent).toContain('Waking the server');
    expect((q('waking')!.querySelector('progress') as HTMLProgressElement).value).toBeGreaterThan(0);
    http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
    await fixture.whenStable();
    expect(q('waking')).toBeNull();
    expect((fixture.componentInstance as unknown as { progress: () => number }).progress()).toBe(100);
    expect(q('maintenance')).toBeNull();
  });

  it('shows no unconfirmed sign-out banner on a plain visit', async () => {
    const { q } = await render();
    expect(q('signout-unconfirmed')).toBeNull();
  });

  it.each([
    ['/login?signout=unconfirmed', true],
    ['/login?signout=other', false],
    ['/login?signout=UNCONFIRMED', false], // the match is exact, not case-insensitive
  ])('on %s, warns that sign-out could not be confirmed: %s', async (url, shown) => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([{ path: 'login', component: Login }])] });
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl(url, Login);
    const banner = harness.routeNativeElement!.querySelector('[data-testid=signout-unconfirmed]');
    if (!shown) {
      expect(banner).toBeNull();
      return;
    }
    expect(banner?.getAttribute('role')).toBe('alert');
    expect(banner?.textContent).toContain("Sign-out couldn't be confirmed with the server");
    expect(banner?.textContent).toContain('This browser has forgotten the session');
  });

  it('shows the maintenance banner', async () => {
    const { fixture, http, q } = await render();
    http.expectOne('/api/health').flush({ status: 'ok', version: 'v', maintenance: true });
    await fixture.whenStable();
    expect(q('maintenance')?.textContent).toContain('maintenance');
  });

  it('says when the server is unreachable', async () => {
    const { fixture, el, http } = await render();
    vi.useFakeTimers();
    for (let i = 0; i <= HealthService.maxAttempts; i++) {
      http.expectOne('/api/health').flush('down', { status: 503, statusText: 'Service Unavailable' });
      vi.advanceTimersByTime(HealthService.retryEveryMs);
    }
    fixture.detectChanges();
    expect(el.textContent).toContain("isn't answering");
    expect(el.querySelector('[data-testid="api-blocked"]')).toBeNull();
  });

  it('says at once when the browser or an extension blocks the probe (#689)', async () => {
    const { fixture, el, http } = await render();
    vi.useFakeTimers();
    for (let i = 0; i < HealthService.blockedAfter; i++) {
      http.expectOne('/api/health').error(new ProgressEvent('error')); // status 0, no time passed: refused locally
      vi.advanceTimersByTime(HealthService.retryEveryMs);
    }
    http.expectNone('/api/health');
    fixture.detectChanges();
    expect(el.querySelector('[data-testid="api-blocked"]')?.textContent).toContain(
      'Your browser or an extension blocked the connection to the API. Allow it for this site and reload.',
    );
    expect(el.querySelector('[data-testid="waking"]')).toBeNull();
    expect(el.textContent).not.toContain("isn't answering");
  });

  it('asks for both fields, then signs in and goes to positions', async () => {
    const { fixture, el, http, q } = await render();
    http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const track = vi.spyOn(TestBed.inject(AnalyticsService), 'track');

    await submit(fixture, el, ' ', '');
    expect(q('login-error')?.textContent).toContain('Enter your email and password');

    await submit(fixture, el, ' a@example.com ', 'pw');
    expect((q('sign-in') as HTMLButtonElement).disabled).toBe(true);
    const req = http.expectOne('/api/auth/login');
    expect(req.request.body).toEqual({ email: 'a@example.com', password: 'pw' });
    req.flush({ tokenType: 'Bearer', accessToken: 'a', expiresIn: 300, refreshToken: 'r' });
    http.expectOne('/api/me').flush({ email: 'a@example.com', roles: ['viewer'], expiresAt: 'x' });
    expect(navigate).toHaveBeenCalledWith(['/positions']);
    expect(track).toHaveBeenCalledExactlyOnceWith('cda-login'); // ADR-0034: the Umami count of sign-ins
    sessionStorage.clear();
  });

  for (const [status, message] of [
    [401, 'Invalid email or password'],
    [429, 'Too many attempts'],
    [503, 'Down for maintenance'],
    [0, 'Could not reach the server'],
  ] as const) {
    it(`explains a ${status} from login`, async () => {
      const { fixture, el, http, q } = await render();
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
      await submit(fixture, el, 'a@example.com', 'pw');
      const req = http.expectOne('/api/auth/login');
      if (status === 0) req.error(new ProgressEvent('error'));
      else req.flush('no', { status, statusText: 'x' });
      await fixture.whenStable();
      expect(q('login-error')?.textContent).toContain(message);
      expect((q('sign-in') as HTMLButtonElement).disabled).toBe(false);
    });
  }

  it('treats a non-HTTP error like a network failure', async () => {
    const { fixture, el, http, q } = await render();
    http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
    const auth = (await import('../core/auth.service')).AuthService;
    const { throwError } = await import('rxjs');
    vi.spyOn(TestBed.inject(auth), 'login').mockReturnValue(throwError(() => new Error('weird')));
    await submit(fixture, el, 'a@example.com', 'pw');
    expect(q('login-error')?.textContent).toContain('Could not reach the server');
  });

  it('copes with a form that has no fields', async () => {
    const { fixture, el, http, q } = await render();
    http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
    el.querySelectorAll('input').forEach((i) => i.remove());
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    await fixture.whenStable();
    expect(q('login-error')?.textContent).toContain('Enter your email');
  });

  describe('Request a demo account (#539)', () => {
    it.each([
      ['a 404 (the feature is off)', (r: TestRequest) => r.flush(null, { status: 404, statusText: 'Not Found' })],
      ['a maintenance 503', (r: TestRequest) => r.flush(null, { status: 503, statusText: 'x' })],
      ['a network error', (r: TestRequest) => r.error(new ProgressEvent('error'))],
      ['a 200 that is not the 204 probe answer', (r: TestRequest) => r.flush({}, { status: 200, statusText: 'OK' })],
    ])('hides the link on %s', async (_, answer) => {
      const { fixture, http, q } = await render();
      expect(q('request-demo-link')).toBeNull(); // hidden until the probe answers
      answer(http.expectOne({ method: 'GET', url: '/api/access-requests' }));
      await fixture.whenStable();
      expect(q('request-demo-link')).toBeNull();
    });

    it('probes again once /health is ready after a cold start, and shows the link then (#639)', async () => {
      const { fixture, http, q } = await render();
      expect(q('waking')).not.toBeNull();
      // The first probe fails while the server is still waking.
      http.expectOne({ method: 'GET', url: '/api/access-requests' }).error(new ProgressEvent('error'));
      await fixture.whenStable();
      expect(q('request-demo-link')).toBeNull();
      http.expectNone({ method: 'GET', url: '/api/access-requests' }); // no retry while waking
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
      await fixture.whenStable();
      http.expectOne({ method: 'GET', url: '/api/access-requests' }).flush(null, { status: 204, statusText: 'No Content' });
      await fixture.whenStable();
      expect(q('request-demo-link')).not.toBeNull();
      http.verify(); // exactly one re-probe
    });

    it('keeps the link hidden when the re-probe after ready also says off', async () => {
      const { fixture, http, q } = await render();
      http.expectOne({ method: 'GET', url: '/api/access-requests' }).flush(null, { status: 404, statusText: 'Not Found' });
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
      await fixture.whenStable();
      http.expectOne({ method: 'GET', url: '/api/access-requests' }).flush(null, { status: 404, statusText: 'Not Found' });
      await fixture.whenStable();
      expect(q('request-demo-link')).toBeNull();
      http.verify();
    });

    it('does not probe again when the first probe answered 204', async () => {
      const { fixture, http, q } = await render();
      http.expectOne({ method: 'GET', url: '/api/access-requests' }).flush(null, { status: 204, statusText: 'No Content' });
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v' });
      await fixture.whenStable();
      expect(q('request-demo-link')).not.toBeNull();
      http.verify();
    });

    it('shows the link on a 204, swaps to the form and back, keeping the maintenance banner', async () => {
      const { fixture, http, q } = await render();
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v', maintenance: true });
      http.expectOne({ method: 'GET', url: '/api/access-requests' }).flush(null, { status: 204, statusText: 'No Content' });
      await fixture.whenStable();
      const link = q('request-demo-link') as HTMLButtonElement;
      expect(link.type).toBe('button'); // never submits the sign-in form
      expect(link.textContent).toContain('Request a demo account');
      link.click();
      await fixture.whenStable();
      expect(q('sign-in')).toBeNull();
      expect(q('request-demo')).not.toBeNull();
      expect(q('request-maintenance')).not.toBeNull();
      (q('request-back') as HTMLButtonElement).click();
      await fixture.whenStable();
      expect(q('request-demo')).toBeNull();
      expect(q('sign-in')).not.toBeNull();
    });
  });
});
