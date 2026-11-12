import { Page } from '@playwright/test';
import { adminTest as test, expect } from './session';
import { watchConsole } from './helpers';

/**
 * #541 (ADR-0029): the admin "Access requests" page against the local stack, as the run's throwaway admin created
 * with Desk.UserAdmin. Needs ACCESS_REQUESTS_ENABLED=true (e2e/docker-compose.e2e.yml). Local stack only: approving
 * creates a demo viewer account in that database.
 *
 * One request is sent per run (the per-IP window allows 3 an hour, and request-demo.spec.ts sends one too). If the
 * window is spent anyway (a local rerun), the test approves whichever pending request the list shows first.
 * Screenshots mask the one-time password, so no generated password lands in docs/screenshots.
 */
const dir = '../docs/screenshots';

async function setTheme(page: Page, theme: 'dark' | 'light') {
  await page.evaluate((t) => (document.documentElement.dataset['theme'] = t), theme);
  await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
}

test.describe('Access requests (#541, ADR-0029)', () => {
  test('approve flow: confirm, the one-time password panel, close clears it; delete an approved request', async ({ page }) => {
    const errors = watchConsole(page);
    const email = `e2e-admin-${Date.now()}@example.com`;
    // The fill-time check wants the form open for 3 s; a startedAt in the past says so.
    const sent = await page.request.post('/api/access-requests', {
      data: { email, name: 'E2E visitor', purpose: 'Trying the desk from the admin e2e.', website: '', startedAt: new Date(Date.now() - 5_000).toISOString() },
    });
    expect([202, 429]).toContain(sent.status());

    await page.addInitScript(() => localStorage.setItem('desk.settings', JSON.stringify({ theme: 'dark', palette: 'standard', negatives: 'minus' })));
    const listed = page.waitForResponse((r) => new URL(r.url()).pathname === '/api/admin/access-requests' && r.request().method() === 'GET');
    const counted = page.waitForResponse((r) => new URL(r.url()).pathname === '/api/admin/access-requests/summary');
    await page.goto('/admin/access-requests');
    const list = await listed;
    const summary = await counted;
    expect(list.status()).toBe(200);
    expect(list.headers()['cache-control']).toContain('no-store');
    await expect(page.getByRole('link', { name: /Access requests/ })).toBeVisible();
    await expect(page.getByTestId('filter-pending')).toHaveAttribute('aria-pressed', 'true');
    // The counter reads the #542 summary; until a stack has it, the page hides the counter and the browser logs the 404.
    if (summary.status() === 200) {
      const { active, max } = (await summary.json()) as { active: number; max: number };
      await expect(page.getByTestId('demo-counter')).toHaveText(`Demo accounts: ${active} / ${max}`);
    } else {
      expect(summary.status()).toBe(404);
      await expect(page.getByTestId('demo-counter')).toHaveCount(0);
    }

    const table = page.getByTestId('requests');
    await expect(table).toBeVisible();
    const row = sent.status() === 202 ? table.locator('tbody tr', { hasText: email }) : table.locator('tbody tr').first();
    await expect(row).toBeVisible();
    const who = (await row.locator('th').innerText()).trim();

    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.waitForTimeout(300);
      await page.screenshot({ path: `${dir}/access-requests-${theme}.png` });
    }
    await setTheme(page, 'dark');

    // Approve, confirmed in the page (never window.confirm: a native dialog would fail this test).
    page.on('dialog', (d) => { throw new Error(`unexpected native dialog: ${d.type()}`); });
    await row.getByRole('button', { name: `Approve ${who}` }).click();
    const confirm = page.getByTestId('confirm');
    await expect(confirm).toBeVisible();
    await expect(confirm).toContainText(who);
    await expect(page.getByTestId('confirm-cancel')).toBeFocused();
    const approved = page.waitForResponse((r) => r.url().endsWith('/approve') && r.request().method() === 'POST');
    await page.getByTestId('confirm-ok').click();
    const approval = await approved;
    expect(approval.status()).toBe(200);
    expect(approval.headers()['cache-control']).toContain('no-store');

    const panel = page.getByTestId('password-panel');
    await expect(panel).toBeVisible();
    await expect(panel).toContainText(who);
    const shown = page.getByTestId('password');
    expect((await shown.innerText()).trim().length).toBeGreaterThanOrEqual(14);
    await expect(page.getByTestId('expires')).toContainText('UTC');
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.waitForTimeout(300);
      await page.screenshot({ path: `${dir}/access-requests-password-${theme}.png`, mask: [shown] });
    }
    // Nothing kept it: not in either storage after the approval.
    const stored = await page.evaluate(() => JSON.stringify({ ...sessionStorage }) + JSON.stringify({ ...localStorage }));
    expect(stored).not.toContain(await shown.innerText());

    await page.getByTestId('close-panel').click();
    await expect(panel).toHaveCount(0);
    await expect(page.getByTestId('password')).toHaveCount(0);

    // The approved request: deleting it says the account stays, and names the CLI.
    await page.getByTestId('filter-approved').click();
    const approvedRow = table.locator('tbody tr', { hasText: who });
    await expect(approvedRow).toBeVisible();
    await approvedRow.getByRole('button', { name: `Delete the request from ${who}` }).click();
    await expect(page.getByTestId('account-stays')).toContainText('Desk.UserAdmin');
    const deleted = page.waitForResponse((r) => r.request().method() === 'DELETE' && new URL(r.url()).pathname.startsWith('/api/admin/access-requests/'));
    await page.getByTestId('confirm-ok').click();
    expect((await deleted).status()).toBe(204);
    await expect(page.getByTestId('notice')).toContainText('Desk.UserAdmin');
    await expect(table.locator('tbody tr', { hasText: who })).toHaveCount(0);
    const summaryMissing = summary.status() === 404;
    expect(errors.filter((e) => !(summaryMissing && /404 \(Not Found\)/.test(e)))).toEqual([]);
  });
});
