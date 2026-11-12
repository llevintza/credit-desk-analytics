import { Page } from '@playwright/test';
import { adminTest as test, expect } from './session';
import { watchConsole } from './helpers';

/**
 * #649 (ADR-0034 §6): the admin "Access monitor" page against the local stack, as the run's throwaway admin. The e2e
 * compose override passes ANALYTICS_KEY_SECRET through from the caller's environment (#676): unset (CI), the telemetry
 * is off and the page says so; set to a locally generated value, the admin's own sign-ins show under its key, and the
 * audited account map and lookup resolve it. Local stack only; no secret value is ever committed.
 */
const admin = process.env.DESK_ADMIN_EMAIL ?? '';
const dir = '../docs/screenshots';
const base = '/api/admin/access-monitor';

async function setTheme(page: Page, theme: 'dark' | 'light') {
  await page.evaluate((t) => (document.documentElement.dataset['theme'] = t), theme);
  await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
}

test.describe('Access monitor (#649, ADR-0034 §6)', () => {
  test('reads sign-ins and alerts live, resolves keys only on request, and shows the DB-IP attribution', async ({ page }) => {
    const errors = watchConsole(page);
    const loaded = page.waitForResponse((r) => new URL(r.url()).pathname === base && r.request().method() === 'GET');
    await page.goto('/admin/access-monitor');
    const res = await loaded;
    expect(res.status()).toBe(200);
    expect(res.headers()['cache-control']).toContain('no-store');
    expect(new URL(res.url()).searchParams.get('days')).toBe('7');
    const { enabled } = (await res.json()) as { enabled: boolean };
    test.info().annotations.push({
      type: 'telemetry',
      description: enabled
        ? 'ANALYTICS_KEY_SECRET set: checking the admin sees its own sign-ins'
        : 'ANALYTICS_KEY_SECRET unset (CI): sign-in checks skipped; asserting the telemetry-off state instead',
    });
    console.log(`[access-monitor] ${test.info().annotations.at(-1)?.description}`);

    await expect(page.getByRole('link', { name: /Access monitor/ })).toHaveAttribute('aria-keyshortcuts', 'Alt+8');
    await expect(page.getByTestId('window-7')).toHaveAttribute('aria-pressed', 'true');
    await expect(page.getByTestId('caption')).toContainText('pseudonymous');
    await expect(page.getByTestId('dbip').getByRole('link', { name: 'IP Geolocation by DB-IP' })).toHaveAttribute('href', 'https://db-ip.com');

    const accounts = page.waitForResponse((r) => new URL(r.url()).pathname === `${base}/accounts`);
    if (enabled) {
      await expect(page.getByTestId('disabled')).toHaveCount(0);
      // The admin's own sign-in is in the table once the audit writer has flushed (1 s in the e2e override).
      await expect(async () => {
        await page.getByTestId('refresh').click();
        await expect(page.getByTestId('keys').locator('tbody tr').first()).toBeVisible({ timeout: 2_000 });
      }).toPass({ timeout: 30_000 });
      await expect(page.getByTestId('events')).toContainText('Signed in');

      // Accounts are resolved only on request, and the server audits it.
      await expect(page.getByTestId('keys')).not.toContainText(admin);
      await page.getByTestId('show-accounts').click();
      const map = await accounts;
      expect(map.status()).toBe(200);
      expect(map.headers()['cache-control']).toContain('no-store');
      await expect(page.getByTestId('keys')).toContainText(admin);

      const looked = page.waitForResponse((r) => new URL(r.url()).pathname === `${base}/lookup`);
      await page.getByTestId('lookup-input').fill(admin);
      await page.getByTestId('lookup').click();
      const lookup = await looked;
      expect(lookup.status()).toBe(200);
      expect(lookup.url()).not.toContain('@'); // the email travels in the body only
      await expect(page.getByTestId('lookup-result')).toContainText(`Account ${admin}`);
    } else {
      await expect(page.getByTestId('disabled')).toContainText('ANALYTICS_KEY_SECRET');
      await page.getByTestId('show-accounts').click();
      expect((await accounts).status()).toBe(409);
      await expect(page.getByTestId('accounts-error')).toContainText('ANALYTICS_KEY_SECRET');
    }

    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await page.waitForTimeout(300);
      await page.screenshot({ path: `${dir}/access-monitor-${theme}.png` });
    }

    // With the telemetry off, the account map's 409 is the one expected console error.
    expect(errors.filter((e) => !(!enabled && /409 \(Conflict\)/.test(e)))).toEqual([]);
  });

});
