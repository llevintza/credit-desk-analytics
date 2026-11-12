import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { AccessMonitorPage, DBIP_URL, detailText, whenText, windows } from './access-monitor';
import { AccessAlertView, AccessMonitorReport, AccessMonitorService, AccountKeyMap } from './access-monitor.service';

const URL = AccessMonitorService.url;
const K1 = '3f9a2c0011223344';
const K2 = 'ab12cd0099887766';

const alert = (id: number, over: Partial<AccessAlertView> = {}): AccessAlertView => ({
  id, kind: 'account_failures', scope: 'subject', key: K1, label: 'u-3f9a2c', at: '2026-11-11T14:05:00Z', lastAt: '2026-11-11T14:10:00Z',
  hits: 2, detail: { failures: 6, windowMinutes: 15 }, acknowledgedAt: null, ...over,
});

const report = (over: Partial<AccessMonitorReport> = {}): AccessMonitorReport => ({
  enabled: true, days: 7, from: '2026-11-05T12:00:00Z', openAlerts: 1,
  keys: [
    { key: K1, label: 'u-3f9a2c', known: true, signIns: 3, failures: 6, addresses: 2, countries: ['DE', 'US'], lastSeen: '2026-11-11T14:10:00Z' },
    { key: K2, label: 'u-ab12cd', known: false, signIns: 0, failures: 2, addresses: 1, countries: [], lastSeen: '2026-11-10T09:00:00Z' },
  ],
  alerts: [
    alert(2),
    alert(1, { kind: 'address_failures', scope: 'address', key: 'ffeeddcc00000000', label: 'a-ffeedd', acknowledgedAt: '2026-11-11T15:00:00Z',
      detail: { failures: 10, subjects: 3, windowMinutes: 60 } }),
  ],
  events: [
    { id: 9, at: '2026-11-11T14:10:00Z', key: K1, label: 'u-3f9a2c', addressLabel: 'a-001122', outcome: 'wrong_password', known: true, country: 'DE', uaFamily: 'Chrome/macOS' },
    { id: 8, at: '2026-11-11T14:00:00Z', key: null, label: null, addressLabel: 'a-334455', outcome: 'rate_limited', known: false, country: null, uaFamily: null },
    { id: 7, at: '2026-11-11T13:00:00Z', key: K1, label: 'u-3f9a2c', addressLabel: 'a-001122', outcome: 'success', known: true, country: 'US', uaFamily: 'Chrome/macOS' },
  ],
  ...over,
});

const accountMap = (over: Partial<AccountKeyMap> = {}): AccountKeyMap => ({
  accounts: [{ email: 'admin@example.com', key: K1, label: 'u-3f9a2c', previousKey: K2, previousLabel: 'u-ab12cd' }],
  collisions: [], hasPrevious: true, ...over,
});

describe('Access monitor page (ADR-0034 §6, #649)', () => {
  async function render() {
    TestBed.configureTestingModule({ imports: [AccessMonitorPage], providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(AccessMonitorPage);
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const el = fixture.nativeElement as HTMLElement;
    const q = <T extends HTMLElement = HTMLElement>(id: string) => el.querySelector<T>(`[data-testid=${id}]`);
    const reportReq = (): TestRequest => http.expectOne((r) => r.url === URL);
    const settle = () => fixture.whenStable();
    const click = async (id: string) => { q(id)!.click(); await settle(); };
    return { fixture, http, el, q, reportReq, settle, click };
  }

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('loads 7 days and shows totals, open alerts, per-key counts and the newest attempts with the DB-IP link', async () => {
    const { el, q, reportReq, settle } = await render();
    const req = reportReq();
    expect(req.request.params.get('days')).toBe('7');
    expect(el.querySelector('.skeleton')).not.toBeNull();
    req.flush(report());
    await settle();

    expect(TestBed.inject(AccessMonitorService).openAlerts()).toBe(1); // the badge follows the page
    expect(q('kpi-open')?.textContent).toBe('1');
    expect(q('kpi-open')?.classList).toContain('neg');
    expect(q('kpi-keys')?.textContent).toBe('2');
    expect(q('kpi-signins')?.textContent).toBe('3');
    expect(q('kpi-failures')?.textContent).toBe('8');
    expect(q('caption')?.textContent).toContain('2026-11-05 12:00 UTC');
    expect(q('disabled')).toBeNull();

    // Open only by default: the acknowledged alert is hidden.
    const alerts = q('alerts')!.querySelectorAll('tbody tr');
    expect(alerts.length).toBe(1);
    expect(alerts[0].textContent).toContain('Failed sign-ins (account)');
    expect(alerts[0].textContent).toContain('u-3f9a2c');
    expect(alerts[0].textContent).toContain(K1); // the full key always next to the label
    expect(alerts[0].textContent).toContain('6 failures in 15 min');

    const keys = q('keys')!.querySelectorAll('tbody tr');
    expect(keys[0].textContent).toContain('DE, US');
    expect(keys[0].textContent).toContain('an account');
    expect(keys[1].textContent).toContain('unknown identifier');
    expect(keys[1].textContent).toContain('—');

    const events = q('events')!.querySelectorAll('tbody tr');
    expect(events.length).toBe(3);
    expect(events[0].textContent).toContain('Wrong password');
    expect(events[1].textContent).toContain('Rate limited');
    expect(events[1].textContent).toContain('a-334455');
    expect(events[2].querySelector('.neg')).toBeNull(); // success isn't red

    const link = q('dbip')!.querySelector('a')!;
    expect(link.getAttribute('href')).toBe(DBIP_URL);
    expect(link.getAttribute('rel')).toContain('noopener');
  });

  it('has no alerts or totals before a report arrives', async () => {
    const { fixture, reportReq } = await render();
    const page = fixture.componentInstance as unknown as { alerts: () => AccessAlertView[]; totals: () => { keys: number; signIns: number; failures: number } };
    expect(page.alerts()).toEqual([]);
    expect(page.totals()).toEqual({ keys: 0, signIns: 0, failures: 0 });
    reportReq().flush(report());
  });

  it('shows acknowledged alerts on request and empty states', async () => {
    const { q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();
    await click('open-only');
    const rows = q('alerts')!.querySelectorAll('tbody tr');
    expect(rows.length).toBe(2);
    expect(rows[1].classList).toContain('acked');
    expect(rows[1].textContent).toContain('Seen 2026-11-11 15:00 UTC');
    expect(rows[1].textContent).toContain('10 failures, 3 accounts in 60 min');
    expect(q('ack-1')).toBeNull();

    await click('refresh');
    reportReq().flush(report({ keys: [], alerts: [], events: [], openAlerts: 0, enabled: false }));
    await settle();
    expect(q('alerts-empty')?.textContent).toContain('No alerts.');
    expect(q('keys-empty')).not.toBeNull();
    expect(q('events-empty')).not.toBeNull();
    expect(q('disabled')?.textContent).toContain('ANALYTICS_KEY_SECRET');
    await click('open-only');
    expect(q('alerts-empty')?.textContent).toContain('No open alerts.');
  });

  it('changes the window and supersedes the load in flight', async () => {
    const { http, q, reportReq, settle, click } = await render();
    const first = reportReq();
    await click('window-30');
    expect(first.cancelled).toBe(true);
    const second = reportReq();
    expect(second.request.params.get('days')).toBe('30');
    expect(q('window-30')?.getAttribute('aria-pressed')).toBe('true');
    second.flush(report({ days: 30 }));
    await settle();
    expect(windows).toEqual([1, 7, 30, 90]);
    expect(q('window-1')?.textContent).toContain('Last 24 h');
    http.verify();
  });

  it('acknowledges an alert and reloads; a failure says so, a 404 just reloads', async () => {
    const { http, q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();

    await click('ack-2');
    expect((q('ack-2') as HTMLButtonElement).disabled).toBe(true);
    const ack = http.expectOne(`${URL}/alerts/2/acknowledge`);
    expect(ack.request.method).toBe('POST');
    ack.flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    reportReq().flush(report());
    await settle();
    expect(q('ack-error')).toBeNull();

    await click('ack-2');
    http.expectOne(`${URL}/alerts/2/acknowledge`).flush({ title: 'No such alert' }, { status: 404, statusText: 'Not Found' });
    await settle();
    reportReq().flush(report({ alerts: [], openAlerts: 0 }));
    await settle();
    expect(q('ack-error')).toBeNull();
    expect(TestBed.inject(AccessMonitorService).openAlerts()).toBe(0);
  });

  it('reports a failed acknowledge and ignores a second click while one is in flight', async () => {
    const { fixture, http, q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();
    const page = fixture.componentInstance as unknown as { acknowledge: (a: AccessAlertView) => void };
    await click('ack-2');
    page.acknowledge(alert(2)); // ignored: one in flight
    http.expectOne(`${URL}/alerts/2/acknowledge`).flush(null, { status: 500, statusText: 'Error' });
    await settle();
    reportReq().flush(report());
    await settle();
    expect(q('ack-error')?.textContent).toContain('Could not acknowledge');
  });

  it('reveals the account map (audited) next to each key, with the previous secret, and hides it again', async () => {
    const { http, el, q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();

    await click('show-accounts');
    expect((q('show-accounts') as HTMLButtonElement).disabled).toBe(true);
    const req = http.expectOne(`${URL}/accounts`);
    expect(req.request.method).toBe('GET');
    req.flush(accountMap());
    await settle();

    const keys = q('keys')!.querySelectorAll('tbody tr');
    expect(keys[0].textContent).toContain('admin@example.com');
    expect(keys[1].textContent).toContain('admin@example.com (previous secret)');
    expect(q('alerts')!.textContent).toContain('admin@example.com');
    expect(q('collisions')).toBeNull();

    await click('hide-accounts');
    expect(el.textContent).not.toContain('admin@example.com');
    expect(q('show-accounts')).not.toBeNull();
  });

  it('says when a key is not in the map, warns on a collision, and reports an off key or an error', async () => {
    const { http, q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();

    await click('show-accounts');
    http.expectOne(`${URL}/accounts`).flush(accountMap({ accounts: [{ email: 'x@example.com', key: K2, label: 'u-ab12cd', previousKey: null, previousLabel: null }], collisions: [K2] }));
    await settle();
    expect(q('keys')!.querySelectorAll('tbody tr')[0].textContent).toContain('not in the map');
    expect(q('collisions')?.textContent).toContain(K2);

    await click('hide-accounts');
    await click('show-accounts');
    http.expectOne(`${URL}/accounts`).flush({ title: 'Analytics key is off' }, { status: 409, statusText: 'Conflict' });
    await settle();
    expect(q('accounts-error')?.textContent).toContain('ANALYTICS_KEY_SECRET');

    await click('show-accounts');
    http.expectOne(`${URL}/accounts`).flush(null, { status: 500, statusText: 'Error' });
    await settle();
    expect(q('accounts-error')?.textContent).toContain('Could not load the accounts');
  });

  it('looks up an email in the body, shows both keys, and clears', async () => {
    const { http, q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();

    const input = q<HTMLInputElement>('lookup-input')!;
    input.value = '  someone@example.com ';
    await click('lookup');
    const req = http.expectOne(`${URL}/lookup`);
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ identifier: 'someone@example.com' });
    expect(req.request.urlWithParams).not.toContain('someone');
    req.flush({ identifierKey: K2, identifierLabel: 'u-ab12cd', account: { email: 'someone@example.com', key: K1, label: 'u-3f9a2c', previousKey: K2, previousLabel: 'u-ab12cd' } });
    await settle();
    const panel = q('lookup-result')!;
    expect(panel.textContent).toContain(K2);
    expect(panel.textContent).toContain('Account someone@example.com');
    expect(panel.textContent).toContain('previous secret');

    input.value = 'nobody@example.com';
    await click('lookup');
    http.expectOne(`${URL}/lookup`).flush({ identifierKey: K2, identifierLabel: 'u-ab12cd', account: null });
    await settle();
    expect(q('lookup-result')?.textContent).toContain('No account has this email.');

    await click('clear-lookup');
    expect(q('lookup-result')).toBeNull();
    expect(input.value).toBe('');
  });

  it('refuses an empty or too-long lookup locally and reports 400, 409 and other failures', async () => {
    const { http, q, reportReq, settle, click } = await render();
    reportReq().flush(report());
    await settle();
    const input = q<HTMLInputElement>('lookup-input')!;

    input.value = '   ';
    await click('lookup');
    expect(q('lookup-error')?.textContent).toContain('at most 256');
    input.value = 'a'.repeat(257);
    await click('lookup');
    expect(q('lookup-error')?.textContent).toContain('at most 256');

    for (const [status, text] of [[400, 'at most 256'], [409, 'ANALYTICS_KEY_SECRET'], [500, 'Could not look that up']] as const) {
      input.value = 'x@example.com';
      await click('lookup');
      http.expectOne(`${URL}/lookup`).flush(null, { status, statusText: 'x' });
      await settle();
      expect(q('lookup-error')?.textContent).toContain(text);
    }
  });

  it('shows a forbidden tile on 403 and a retry on other failures', async () => {
    const { q, reportReq, settle, click } = await render();
    reportReq().flush(null, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(q('forbidden')).not.toBeNull();

    await click('refresh');
    reportReq().flush(null, { status: 500, statusText: 'Error' });
    await settle();
    expect(q('error')).not.toBeNull();
    await click('retry');
    reportReq().flush(report());
    await settle();
    expect(q('monitor')).not.toBeNull();
  });

});

describe('Access monitor text', () => {
  it('describes each alert kind from its counts', () => {
    expect(detailText({ kind: 'account_failures', detail: { failures: 5, windowMinutes: 15 } })).toBe('5 failures in 15 min');
    expect(detailText({ kind: 'address_failures', detail: { failures: 2, subjects: 3, windowMinutes: 60 } })).toBe('2 failures, 3 accounts in 60 min');
    expect(detailText({ kind: 'several_places', detail: { countries: ['DE', 'US'], addresses: 2, windowHours: 12 } })).toBe('DE, US · 2 addresses in 12 h');
    expect(detailText({ kind: 'several_places', detail: { countries: [], addresses: 4, windowHours: 12 } })).toBe('4 addresses in 12 h');
    expect(detailText({ kind: 'new_user_agent', detail: { new: ['Firefox/Linux', 3], known: 1 } })).toBe('Firefox/Linux (1 known before)');
    expect(detailText({ kind: 'account_failures', detail: { failures: 'x' } })).toBe('0 failures in 0 min');
    expect(detailText({ kind: 'several_places', detail: { countries: 'DE' } })).toBe('0 addresses in 0 h');
    expect(detailText({ kind: 'nope' as never, detail: {} })).toBe('');
    expect(whenText(null)).toBe('—');
  });
});

describe('AccessMonitorService badge', () => {
  it('loads the open count, and clears it when the summary fails', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const service = TestBed.inject(AccessMonitorService);
    const http = TestBed.inject(HttpTestingController);
    expect(service.openAlerts()).toBeNull();
    service.refreshBadge().subscribe();
    http.expectOne(`${URL}/summary`).flush({ open: 4 });
    expect(service.openAlerts()).toBe(4);
    service.refreshBadge().subscribe();
    http.expectOne(`${URL}/summary`).flush(null, { status: 403, statusText: 'Forbidden' });
    expect(service.openAlerts()).toBeNull();
    http.verify();
  });
});
