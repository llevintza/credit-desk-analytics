import { Page } from '@playwright/test';
import { expect, flushSession, test, withSession } from './session';
import { gridReady } from './helpers';

/** README §11: every page in dark and light, saved to docs/screenshots/ and attached to the PR. */
const pages = [
  { path: '/positions', name: 'positions' },
  { path: '/funds', name: 'fund-performance' },
  { path: '/insights', name: 'insights' },
  { path: '/deals', name: 'deals' },
  { path: '/lab', name: 'performance-lab' },
];
const dir = '../docs/screenshots';

async function setTheme(page: Page, theme: 'dark' | 'light') {
  await page.evaluate((t) => localStorage.setItem('desk.settings', JSON.stringify({ theme: t, palette: 'standard', negatives: 'minus' })), theme);
}

for (const theme of ['dark', 'light'] as const) {
  test(`screenshots: every page, ${theme}`, async ({ page }) => {
    await page.goto('/positions');
    await setTheme(page, theme);
    for (const p of pages) {
      await page.goto(p.path);
      await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
      if (p.name === 'positions') await gridReady(page);
      if (p.name === 'fund-performance') await expect(page.getByTestId('caption')).toBeVisible();
      if (p.name === 'insights') await expect(page.locator('[data-state=ready]')).toHaveCount(20);
      if (p.name === 'deals') {
        // A deal with a full capital structure open in the detail, so the screenshot shows master and detail.
        await page.locator('[data-testid=deal-grid] [role=row][row-index="0"] [col-id=name]').click();
        await expect(page.getByTestId('capital-stack')).toBeVisible();
      }
      if (p.name === 'performance-lab') {
        // A few real runs in the results table, the last block in the grid.
        for (const [toggle, id] of [[null, 1], ['format-rows', 2], ['format-msgpack', 3]] as const) {
          if (toggle) await page.getByTestId(toggle).click();
          await page.getByTestId('run').click();
          await expect(page.getByTestId(`run-${id}`)).toBeVisible();
        }
      }
      await page.waitForTimeout(400);
      await page.screenshot({ path: `${dir}/${p.name}-${theme}.png` });
    }
  });

  test(`screenshots: live marks overlay, ${theme}`, async ({ page }) => {
    // README §6 P6: the overlay on, with marked cells flashing in the accent colour.
    await page.goto('/positions');
    await setTheme(page, theme);
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await gridReady(page);
    await page.getByTestId('live-marks').click();
    await expect(page.getByTestId('live-status')).toContainText('Live');
    await expect(page.locator('.ag-row:not(.summary-row) .ag-cell-data-changed').first()).toBeAttached({ timeout: 30_000 });
    await page.screenshot({ path: `${dir}/positions-live-${theme}.png` });
  });

  test(`screenshots: position daily history, ${theme}`, async ({ page }) => {
    // #629: a row's history panel under the grid, on the daily NYSE-session window.
    await page.goto('/positions');
    await setTheme(page, theme);
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await gridReady(page);
    await page.locator('[row-index="0"] [col-id=deal_name]').first().dblclick();
    await expect(page.getByTestId('history-caption')).toContainText('NYSE sessions');
    await page.waitForTimeout(300);
    await page.screenshot({ path: `${dir}/positions-history-${theme}.png` });
  });

  test(`screenshots: an older session of the daily window, ${theme}`, async ({ page }) => {
    // #661: a mid-window session picked in the as-of selector; latest-only columns read n/a, with the note above.
    await page.goto('/positions');
    await setTheme(page, theme);
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await gridReady(page);
    const options = await page.getByTestId('as-of').locator('option').allTextContents();
    await page.getByTestId('as-of').selectOption(options[10].split(' ')[0]);
    await expect(page.getByTestId('older-session-note')).toBeVisible();
    await expect(page.locator('[row-index="0"]:not(.summary-row) [col-id=oas_bp]').first()).toHaveText('n/a');
    // #667: a Static column's header says it shows the current value, not that session's.
    await page.locator('.ag-header-cell[col-id=deal_name]').hover();
    await expect(page.locator('.ag-tooltip')).toContainText('Current value, not as of');
    await page.waitForTimeout(400);
    await page.screenshot({ path: `${dir}/positions-older-session-${theme}.png` });
  });

  test(`screenshots: login, ${theme}`, async ({ browser }) => {
    const page = await browser.newPage({ viewport: { width: 1600, height: 900 } }); // no session
    await page.goto('/login');
    await setTheme(page, theme);
    await page.reload();
    await expect(page.getByTestId('sign-in')).toBeVisible();
    await page.screenshot({ path: `${dir}/login-${theme}.png` });
    await page.close();
  });

  test(`screenshots: unconfirmed sign-out, ${theme}`, async ({ browser }) => {
    // A fresh context from a copy of the saved session: the 403 route and the local sign-out stay in it, and the
    // fulfilled logout never reaches the server, so the shared session the other tests use stays signed in.
    const context = await browser.newContext({ storageState: '.auth/state.json', viewport: { width: 1600, height: 900 } });
    await withSession(context);
    const page = await context.newPage();
    await page.route('**/api/auth/logout', (route) =>
      route.request().method() === 'POST' ? route.fulfill({ status: 403, body: '' }) : route.continue(),
    );
    await page.goto('/positions');
    await setTheme(page, theme);
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await page.getByTestId('user-menu').locator('summary').click();
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/login\?signout=unconfirmed$/);
    await expect(page.getByTestId('signout-unconfirmed')).toBeVisible();
    await page.screenshot({ path: `${dir}/signout-unconfirmed-${theme}.png` });
    await flushSession(); // this context's refresh renewed the shared session's token (#353)
    await context.close();
  });
}
