import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { throwError } from 'rxjs';
import { AccessRequestService } from './access-request.service';
import { CONFIRMATION, PRIVACY_NOTICE, RequestDemo, retryWhen } from './request-demo';
import { AnalyticsService } from '../core/analytics/analytics.service';

let pending: HttpTestingController | undefined;

async function render(maintenance = false) {
  TestBed.configureTestingModule({
    imports: [RequestDemo],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(RequestDemo);
  fixture.componentRef.setInput('maintenance', maintenance);
  await fixture.whenStable();
  const el = fixture.nativeElement as HTMLElement;
  const http = TestBed.inject(HttpTestingController);
  pending = http;
  const q = (id: string) => el.querySelector(`[data-testid=${id}]`);
  const type = async (id: string, value: string) => {
    const input = q(id) as HTMLInputElement | HTMLTextAreaElement;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  };
  const submit = async () => {
    el.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await fixture.whenStable();
  };
  return { fixture, el, http, q, type, submit };
}

const button = (q: (id: string) => Element | null) => q('request-submit') as HTMLButtonElement;

describe('RequestDemo', () => {
  afterEach(() => {
    pending?.verify();
    pending = undefined;
  });

  it('renders the privacy notice word for word from ADR-0029 §4', async () => {
    // Copied by hand from docs/adr/0029-demo-access-requests.md §4; a change there must change both.
    const adr =
      'We store the email address, and the name and purpose if you give them, only to decide on your request and to ' +
      'run a demo account if we approve it. Pending and rejected requests are deleted after 30 days. If we approve, we ' +
      'keep the request until 30 days after your account expires, then delete it with the account. We don\'t share it ' +
      'with anyone or use it for anything else. To have it deleted sooner, contact the site owner through the ' +
      'repository page.';
    expect(PRIVACY_NOTICE).toBe(adr);
    const { q } = await render();
    expect(q('privacy-notice')?.textContent?.trim()).toBe(adr);
  });

  it('labels every field and announces the result in a live region', async () => {
    const { el, q } = await render();
    for (const id of ['request-email', 'request-name', 'request-purpose']) {
      expect(q(id)!.closest('label')?.textContent).toBeTruthy();
    }
    expect(q('request-result')?.getAttribute('aria-live')).toBe('polite');
    expect(el.querySelector('form')?.getAttribute('aria-labelledby')).toBe('request-title');
  });

  it.each([
    ['', 'Enter your email address'],
    ['   ', 'Enter your email address'],
    ['not-an-email', 'Enter a valid email address'],
    ['a@b', 'Enter a valid email address'],
    ['a b@example.com', 'Enter a valid email address'],
    [`${'a'.repeat(250)}@example.com`, 'Enter a valid email address'],
  ])('refuses the email %j without sending', async (email, message) => {
    const { q, type, submit } = await render();
    await type('request-email', email);
    await submit();
    expect(q('request-email-error')?.textContent).toContain(message);
    expect(q('request-email')?.getAttribute('aria-invalid')).toBe('true');
    expect(q('request-email')?.getAttribute('aria-describedby')).toBe('request-email-error');
  });

  it('shows no errors before the first submit', async () => {
    const { q, type } = await render();
    await type('request-email', 'nope');
    expect(q('request-email-error')).toBeNull();
    expect(q('request-email')?.getAttribute('aria-invalid')).toBe('false');
  });

  it('counts the purpose down from 500 and refuses more than 500 characters', async () => {
    const { q, type, submit } = await render();
    expect(q('request-purpose-count')?.textContent).toContain('500 characters left');
    await type('request-purpose', 'abc');
    expect(q('request-purpose-count')?.textContent).toContain('497 characters left');
    await type('request-email', 'a@example.com');
    await type('request-purpose', 'x'.repeat(501));
    await submit();
    expect(q('request-purpose-error')?.textContent).toContain('At most 500 characters');
    await type('request-purpose', 'x'.repeat(500));
    await type('request-name', 'n'.repeat(501));
    await submit();
    expect(q('request-purpose-error')).toBeNull();
    expect(q('request-name-error')?.textContent).toContain('At most 500 characters');
  });

  it('keeps the honeypot out of reach and sends it empty', async () => {
    const { http, q, type, submit } = await render();
    const honeypot = q('request-website') as HTMLInputElement;
    expect(honeypot.tabIndex).toBe(-1);
    expect(honeypot.closest('[aria-hidden=true]')).not.toBeNull();
    await type('request-email', ' Someone@Example.com ');
    await submit();
    const req = http.expectOne(AccessRequestService.url);
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({
      email: 'Someone@Example.com',
      name: null,
      purpose: null,
      website: '',
      startedAt: expect.stringMatching(/^\d{4}-\d{2}-\d{2}T/),
    });
    req.flush({ status: 'received', detail: 'x' }, { status: 202, statusText: 'Accepted' });
  });

  it('passes whatever a bot typed into the honeypot through, for the API to drop', async () => {
    const { http, type, submit } = await render();
    await type('request-email', 'a@example.com');
    await type('request-website', 'spam.example');
    await submit();
    expect(http.expectOne(AccessRequestService.url).request.body.website).toBe('spam.example');
  });

  it('submits once, disables while in flight, then shows the one neutral confirmation (202)', async () => {
    const { fixture, http, q, type, submit } = await render();
    const track = vi.spyOn(TestBed.inject(AnalyticsService), 'track');
    await type('request-email', 'a@example.com');
    await type('request-name', ' Ann ');
    await type('request-purpose', ' Looking around ');
    await submit();
    expect(button(q).disabled).toBe(true);
    expect(button(q).textContent).toContain('Sending');
    await submit(); // a second submit while in flight sends nothing
    const req = http.expectOne(AccessRequestService.url);
    expect(req.request.body).toMatchObject({ name: 'Ann', purpose: 'Looking around' });
    // The body is ignored: whatever the server says, the copy is the same.
    req.flush(
      { status: 'received', detail: 'already requested' },
      { status: 202, statusText: 'Accepted' },
    );
    await fixture.whenStable();
    expect(q('request-confirmation')?.textContent?.trim()).toBe(CONFIRMATION);
    expect(q('request-result')?.textContent).not.toContain('already');
    expect(q('request-submit')).toBeNull();
    expect(track).toHaveBeenCalledExactlyOnceWith('cda-request-demo'); // no email, name or purpose
    await submit(); // and after it, nothing either
    http.expectNone(AccessRequestService.url);
  });

  it('pins the single confirmation: it never mentions an existing account or request', () => {
    expect(CONFIRMATION).toBe(
      "Thanks. If this address can be given access, you'll hear back from the site owner.",
    );
    expect(CONFIRMATION).not.toMatch(/already|exist|duplicate|registered/i);
  });

  for (const [status, headers, body, message] of [
    [
      429,
      { 'Retry-After': '1800' },
      null,
      'Too many requests from this network. Please try again in about 30 minutes.',
    ],
    [
      503,
      { 'Retry-After': '3600' },
      { title: 'Requests are paused' },
      'Requests are paused for now. Please try again in about 1 hour.',
    ],
    [503, {}, null, 'Requests are paused for now. Please try again later.'],
    [400, {}, { errors: {} }, 'Check the email address'],
    [404, {}, null, 'switched off'],
    [500, {}, null, 'Could not reach the server'],
  ] as const) {
    it(`explains a ${status} with Retry-After ${JSON.stringify(headers)} and lets the visitor try again`, async () => {
      const { fixture, http, q, type, submit } = await render();
      await type('request-email', 'a@example.com');
      await submit();
      http.expectOne(AccessRequestService.url).flush(body, { status, statusText: 'x', headers });
      await fixture.whenStable();
      expect(q('request-error')?.getAttribute('role')).toBe('alert');
      expect(q('request-error')?.textContent).toContain(message);
      expect(q('request-maintenance')).toBeNull();
      expect(button(q).disabled).toBe(false);
      await submit();
      http.expectOne(AccessRequestService.url).flush(null, { status: 202, statusText: 'Accepted' });
      await fixture.whenStable();
      expect(q('request-confirmation')).not.toBeNull();
      expect(q('request-error')).toBeNull();
    });
  }

  it('shows the maintenance banner on a maintenance 503', async () => {
    const { fixture, http, q, type, submit } = await render();
    await type('request-email', 'a@example.com');
    await submit();
    http
      .expectOne(AccessRequestService.url)
      .flush(
        { title: 'Maintenance' },
        { status: 503, statusText: 'x', headers: { 'Retry-After': '300' } },
      );
    await fixture.whenStable();
    expect(q('request-maintenance')?.textContent).toContain('Down for maintenance');
    expect(q('request-error')?.textContent).toContain(
      'down for maintenance. Please try again in about 5 minutes.',
    );
  });

  it('shows the maintenance banner when /health reports maintenance', async () => {
    const { q } = await render(true);
    expect(q('request-maintenance')?.getAttribute('role')).toBe('status');
  });

  it('explains a network error', async () => {
    const { fixture, http, q, type, submit } = await render();
    await type('request-email', 'a@example.com');
    await submit();
    http.expectOne(AccessRequestService.url).error(new ProgressEvent('error'));
    await fixture.whenStable();
    expect(q('request-error')?.textContent).toContain('Could not reach the server');
  });

  it('treats a non-HTTP error like a network failure', async () => {
    const { fixture, q, type, submit } = await render();
    vi.spyOn(TestBed.inject(AccessRequestService), 'submit').mockReturnValue(
      throwError(() => new Error('weird')),
    );
    await type('request-email', 'a@example.com');
    await submit();
    await fixture.whenStable();
    expect(q('request-error')?.textContent).toContain('Could not reach the server');
  });

  it('goes back to sign in', async () => {
    const { fixture, q } = await render();
    const closed = vi.fn();
    fixture.componentInstance.closed.subscribe(closed);
    (q('request-back') as HTMLButtonElement).click();
    expect(closed).toHaveBeenCalledOnce();
  });
});

describe('retryWhen', () => {
  it.each([
    [null, 'later'],
    ['', 'later'],
    ['Wed, 21 Oct 2026 07:28:00 GMT', 'later'],
    ['-5', 'later'],
    ['0', 'in 1 second'],
    ['1', 'in 1 second'],
    ['45', 'in 45 seconds'],
    ['60', 'in about 1 minute'],
    ['61', 'in about 2 minutes'],
    ['3600', 'in about 1 hour'],
    ['7200', 'in about 2 hours'],
    [' 300 ', 'in about 5 minutes'],
  ])('reads %j as %j', (header, text) => {
    expect(retryWhen(header)).toBe(text);
  });
});
