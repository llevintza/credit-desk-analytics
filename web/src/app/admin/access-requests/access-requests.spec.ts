import { TestBed } from '@angular/core/testing';
import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { AccessRequestAdminService, AccessRequestView } from './access-request-admin.service';
import { ACCOUNT_STAYS_HINT, AccessRequestsPage, explain, whenText } from './access-requests';

const URL = AccessRequestAdminService.url;
/** A generated-looking one-time secret for the test double; built, not a literal, and never a real account's. */
const ONE_TIME = ['Gen', 'erated', '-', 'x'.repeat(14)].join('');

const row = (id: number, over: Partial<AccessRequestView> = {}): AccessRequestView => ({
  id, email: `visitor${id}@example.com`, name: `Visitor ${id}`, purpose: 'Trying the desk.', status: 'pending',
  createdAt: '2026-11-10T09:30:00Z', decidedAt: null, decidedBy: null, accountId: null, ...over,
});

interface Internals { issued: () => unknown; copied: () => string; confirm: () => void }

describe('Access requests page (ADR-0029, #541)', () => {
  async function render() {
    TestBed.configureTestingModule({ imports: [AccessRequestsPage], providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(AccessRequestsPage);
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const el = fixture.nativeElement as HTMLElement;
    const q = (id: string) => el.querySelector<HTMLElement>(`[data-testid="${id}"]`);
    const settle = () => fixture.whenStable();
    const click = async (id: string) => {
      q(id)!.click();
      await settle();
    };
    const listReq = (): TestRequest => http.expectOne((r) => r.method === 'GET' && r.url === URL);
    const summaryReq = (): TestRequest => http.expectOne((r) => r.url === `${URL}/summary`);
    /** The first load: the list (pending) and the counter. */
    const load = async (rows: AccessRequestView[], summary: object | null = { active: 3, max: 25 }) => {
      const list = listReq();
      expect(list.request.params.get('status')).toBe('pending');
      list.flush(rows);
      if (summary) summaryReq().flush(summary);
      else summaryReq().flush(null, { status: 404, statusText: 'Not Found' });
      await settle();
    };
    /** After an action the page reloads both. */
    const reloaded = async (rows: AccessRequestView[], summary = { active: 4, max: 25 }) => {
      await settle();
      listReq().flush(rows);
      summaryReq().flush(summary);
      await settle();
    };
    const internals = () => fixture.componentInstance as unknown as Internals;
    return { fixture, http, el, q, settle, click, listReq, summaryReq, load, reloaded, internals };
  }

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('loads pending requests newest first, with the demo account counter', async () => {
    const { el, q, load } = await render();
    expect(el.querySelector('.skeleton')).not.toBeNull();
    await load([row(2, { name: null, purpose: null }), row(1)]);

    expect(el.querySelector('.skeleton')).toBeNull();
    const rows = q('requests')!.querySelectorAll('tbody tr');
    expect(rows.length).toBe(2);
    expect(rows[0].textContent).toContain('visitor2@example.com');
    expect(rows[0].textContent).toContain('—');
    expect(rows[1].textContent).toContain('Trying the desk.');
    expect(rows[1].textContent).toContain('2026-11-10 09:30 UTC');
    expect(q('approve-1')).not.toBeNull();
    expect(q('reject-1')).not.toBeNull();
    expect(q('delete-1')).not.toBeNull();
    expect(q('demo-counter')?.textContent).toContain('Demo accounts: 3 / 25');
    expect(q('demo-counter')?.classList.contains('bad')).toBe(false);
    expect(q('filter-pending')?.getAttribute('aria-pressed')).toBe('true');
  });

  it('shows the empty state, and hides the counter when the API has no summary', async () => {
    const { q, load } = await render();
    await load([], null);
    expect(q('empty')?.textContent).toContain('No pending requests.');
    expect(q('demo-counter')).toBeNull();
  });

  it('says when the feature is off (404) or the user is no admin (403)', async () => {
    const { q, listReq, summaryReq, click, settle } = await render();
    listReq().flush(null, { status: 404, statusText: 'Not Found' });
    summaryReq().flush(null, { status: 404, statusText: 'Not Found' });
    await settle();
    expect(q('off')?.textContent).toContain('ACCESS_REQUESTS_ENABLED');

    await click('reload');
    listReq().flush(null, { status: 403, statusText: 'Forbidden' });
    summaryReq().flush(null, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(q('forbidden')).not.toBeNull();
  });

  it('shows an error with Retry, which reloads', async () => {
    const { q, listReq, summaryReq, click, settle, reloaded } = await render();
    listReq().error(new ProgressEvent('error'));
    summaryReq().flush({ active: 1, max: 25 });
    await settle();
    expect(q('error')?.textContent).toContain('Could not load access requests.');
    await click('retry');
    await reloaded([row(1)]);
    expect(q('requests')).not.toBeNull();
  });

  it('a new filter supersedes the list in flight; All sends no status', async () => {
    const { q, http, click, settle, load } = await render();
    await load([row(1)]);
    await click('filter-approved');
    const approved = http.expectOne((r) => r.url === URL && r.params.get('status') === 'approved');
    await click('filter-all');
    expect(approved.cancelled).toBe(true);
    const all = http.expectOne((r) => r.url === URL);
    expect(all.request.params.has('status')).toBe(false);
    all.flush([row(1), row(2, { status: 'approved', decidedAt: '2026-11-11T08:00:00Z', decidedBy: 'admin@example.com' }), row(3, { status: 'rejected', decidedAt: '2026-11-11T08:00:00Z' })]);
    await settle();
    expect(q('filter-all')?.getAttribute('aria-pressed')).toBe('true');
    // Only a pending request can be approved or rejected; every request can be deleted.
    expect(q('approve-2')).toBeNull();
    expect(q('reject-3')).toBeNull();
    expect(q('delete-2')).not.toBeNull();
    expect(q('row-2')?.textContent).toContain('2026-11-11 08:00 UTC by admin@example.com');
    expect(q('row-3')?.textContent).toContain('2026-11-11 08:00 UTC');
  });

  it('approve: confirm in the page, then the one-time panel with Copy; closing it clears the password', async () => {
    const { q, el, http, click, load, reloaded, settle, internals } = await render();
    await load([row(1)]);
    await click('approve-1');
    expect(q('confirm')?.getAttribute('role')).toBe('alertdialog');
    expect(q('confirm')?.textContent).toContain('visitor1@example.com');
    expect(document.activeElement).toBe(q('confirm-cancel'));
    expect(q('cap-warning')).toBeNull();

    await click('confirm-ok');
    const approve = http.expectOne(`${URL}/1/approve`);
    expect(approve.request.method).toBe('POST');
    expect(q('confirm-ok')?.textContent).toContain('Working…');
    expect((q('confirm-ok') as HTMLButtonElement).disabled).toBe(true);
    approve.flush({ request: row(1, { status: 'approved' }), expiresAt: '2026-11-25T09:30:00Z', portfolios: [1, 2, 3], password: ONE_TIME });
    await reloaded([]);

    expect(q('confirm')).toBeNull();
    expect(q('password-panel')).not.toBeNull();
    expect(q('password')?.textContent).toBe(ONE_TIME);
    expect(q('expires')?.textContent).toContain('2026-11-25 09:30 UTC');
    expect(q('notice')).toBeNull();
    expect(q('demo-counter')?.textContent).toContain('4 / 25');

    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    await click('copy');
    await settle();
    expect(writeText).toHaveBeenCalledWith(ONE_TIME);
    expect(q('copy-status')?.textContent).toBe('Copied.');

    writeText.mockRejectedValueOnce(new Error('denied'));
    await click('copy');
    await settle();
    expect(q('copy-status')?.textContent).toContain('Could not copy');

    await click('close-panel');
    expect(q('password-panel')).toBeNull();
    expect(internals().issued()).toBeNull();
    expect(internals().copied()).toBe('idle');
    expect(el.textContent).not.toContain(ONE_TIME);
    expect(JSON.stringify(sessionStorage)).not.toContain(ONE_TIME);
    expect(JSON.stringify(localStorage)).not.toContain(ONE_TIME);
  });

  it('Copy says so when the browser has no clipboard', async () => {
    const { q, http, click, load, reloaded } = await render();
    await load([row(1)]);
    await click('approve-1');
    await click('confirm-ok');
    http.expectOne(`${URL}/1/approve`).flush({ request: row(1, { status: 'approved' }), expiresAt: null, portfolios: [], password: ONE_TIME });
    await reloaded([]);
    expect(q('expires')).toBeNull();
    Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true });
    await click('copy');
    expect(q('copy-status')?.textContent).toContain('Could not copy');
  });

  it('Escape closes the password panel and clears it; destroying the page clears it too', async () => {
    const { fixture, q, http, click, load, reloaded, settle, internals } = await render();
    await load([row(1)]);
    await click('approve-1');
    await click('confirm-ok');
    http.expectOne(`${URL}/1/approve`).flush({ request: row(1, { status: 'approved' }), expiresAt: null, portfolios: [], password: ONE_TIME });
    await reloaded([]);
    expect(document.activeElement).toBe(q('close-panel'));

    q('password-panel')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(q('password-panel')).not.toBeNull();
    q('password-panel')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(q('password-panel')).toBeNull();
    expect(internals().issued()).toBeNull();

    // Opened again, then the page goes away (navigation): the signal is cleared on destroy.
    await click('reload');
    await reloaded([row(5)]);
    await click('approve-5');
    await click('confirm-ok');
    http.expectOne(`${URL}/5/approve`).flush({ request: row(5, { status: 'approved' }), expiresAt: null, portfolios: [], password: ONE_TIME });
    await reloaded([]);
    const instance = internals();
    expect(instance.issued()).not.toBeNull();
    fixture.destroy();
    expect(instance.issued()).toBeNull();
  });

  it('a repeated approval (no password) says the password was shown once', async () => {
    const { q, http, click, load, reloaded } = await render();
    await load([row(1)]);
    await click('approve-1');
    await click('confirm-ok');
    http.expectOne(`${URL}/1/approve`).flush({ request: row(1, { status: 'approved' }), expiresAt: null, portfolios: [], password: null });
    await reloaded([]);
    expect(q('password-panel')).toBeNull();
    expect(q('notice')?.textContent).toContain('was already approved');
    expect(q('notice')?.getAttribute('role')).toBe('status');
  });

  it('approve 409 (at the cap) shows the API\'s reason; the dialog warns when the counter is at the cap', async () => {
    const { q, http, click, load, reloaded } = await render();
    await load([row(1)], { active: 25, max: 25 });
    expect(q('demo-counter')?.classList.contains('bad')).toBe(true);
    await click('approve-1');
    expect(q('cap-warning')).not.toBeNull();
    await click('confirm-ok');
    http.expectOne(`${URL}/1/approve`).flush(
      { title: 'Too many demo accounts', detail: '25 demo accounts are active, at the cap of 25 (DEMO_ACCOUNTS_MAX).' },
      { status: 409, statusText: 'Conflict' },
    );
    await reloaded([row(1)], { active: 25, max: 25 });
    expect(q('password-panel')).toBeNull();
    expect(q('notice')?.textContent).toBe('Too many demo accounts: 25 demo accounts are active, at the cap of 25 (DEMO_ACCOUNTS_MAX).');
    expect(q('notice')?.getAttribute('role')).toBe('alert');
  });

  it('approve 403 says only an admin can do it', async () => {
    const { q, http, click, load, reloaded } = await render();
    await load([row(1)]);
    await click('approve-1');
    await click('confirm-ok');
    http.expectOne(`${URL}/1/approve`).flush(null, { status: 403, statusText: 'Forbidden' });
    await reloaded([row(1)]);
    expect(q('notice')?.textContent).toContain('Only an admin');
  });

  it('reject: confirm, then reload; 409 (already approved) shows the reason; Cancel and Escape do nothing', async () => {
    const { q, http, click, load, reloaded, settle, internals } = await render();
    await load([row(1), row(2)]);
    internals().confirm(); // no dialog open: nothing to confirm

    await click('reject-1');
    expect(q('confirm')?.textContent).toContain('Reject this request?');
    await click('confirm-cancel');
    expect(q('confirm')).toBeNull();
    await click('reject-1');
    q('confirm')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(q('confirm')).toBeNull();
    http.expectNone(`${URL}/1/reject`);

    await click('reject-1');
    await click('confirm-ok');
    const reject = http.expectOne(`${URL}/1/reject`);
    expect(reject.request.method).toBe('POST');
    // While it runs, Cancel, Escape and a second confirm do nothing.
    await click('confirm-cancel');
    q('confirm')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(q('confirm')).not.toBeNull();
    internals().confirm();
    http.expectNone(`${URL}/1/reject`);
    reject.flush(row(1, { status: 'rejected' }));
    await reloaded([row(2)]);
    expect(q('notice')?.textContent).toBe('Rejected the request from visitor1@example.com.');

    await click('reject-2');
    await click('confirm-ok');
    http.expectOne(`${URL}/2/reject`).flush(
      { title: 'Already approved', detail: 'This request was approved and has an account. Disable the account with Desk.UserAdmin instead.' },
      { status: 409, statusText: 'Conflict' },
    );
    await reloaded([]);
    expect(q('notice')?.textContent).toContain('Already approved: This request was approved');
  });

  it('delete: a pending request; an approved one hints that the account stays', async () => {
    const { q, http, click, load, reloaded, settle } = await render();
    await load([row(1)]);
    await click('delete-1');
    expect(q('account-stays')).toBeNull();
    await click('confirm-ok');
    const del = http.expectOne(`${URL}/1`);
    expect(del.request.method).toBe('DELETE');
    del.flush(null, { status: 204, statusText: 'No Content' });
    await reloaded([]);
    expect(q('notice')?.textContent).toBe('Deleted the request from visitor1@example.com.');

    await click('filter-approved');
    http.expectOne((r) => r.url === URL && r.params.get('status') === 'approved').flush([row(7, { status: 'approved', accountId: 'a1' })]);
    await settle();
    await click('delete-7');
    expect(q('account-stays')?.textContent).toBe(ACCOUNT_STAYS_HINT);
    expect(ACCOUNT_STAYS_HINT).toContain('Desk.UserAdmin');
    await click('confirm-ok');
    http.expectOne(`${URL}/7`).flush(null, { status: 204, statusText: 'No Content' });
    await reloaded([]);
    expect(q('notice')?.textContent).toBe(`Deleted the request from visitor7@example.com. ${ACCOUNT_STAYS_HINT}`);
  });

  it('delete 404 says the request is gone and reloads', async () => {
    const { q, http, click, load, reloaded } = await render();
    await load([row(1)]);
    await click('delete-1');
    await click('confirm-ok');
    http.expectOne(`${URL}/1`).flush({ title: 'No such request' }, { status: 404, statusText: 'Not Found' });
    await reloaded([]);
    expect(q('notice')?.textContent).toContain('no longer exists');
  });
});

describe('access request helpers', () => {
  it('whenText formats UTC to the minute, and a dash for null', () => {
    expect(whenText('2026-11-10T09:30:59Z')).toBe('2026-11-10 09:30 UTC');
    expect(whenText(null)).toBe('—');
  });

  it('explain maps each failure to one sentence', () => {
    const err = (status: number, error: unknown) => new HttpErrorResponse({ status, error });
    expect(explain(err(409, { title: 'Account exists', detail: 'This email already has an account; it was left unchanged.' })))
      .toBe('Account exists: This email already has an account; it was left unchanged.');
    expect(explain(err(409, { title: 'Already rejected' }))).toBe('Already rejected');
    expect(explain(err(409, null))).toContain('changed meanwhile');
    expect(explain(err(409, { title: 7 }))).toContain('changed meanwhile');
    expect(explain(err(403, null))).toContain('Only an admin');
    expect(explain(err(404, null))).toContain('no longer exists');
    expect(explain(err(500, null))).toBe('Could not reach the server. Try again.');
    expect(explain(new Error('boom'))).toBe('Could not reach the server. Try again.');
  });
});
