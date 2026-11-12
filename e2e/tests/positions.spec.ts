import { expect, test } from './session';
import { gridReady, watchConsole, watchQueries } from './helpers';

test.describe('P1 positions (README §6 acceptance)', () => {
  test('scrolling to the last row shows it, and the pinned summary row reflects the filter', async ({ page }) => {
    const errors = watchConsole(page);
    await page.goto('/positions');
    await gridReady(page);
    const total = Number(/(\d+) total/.exec(await page.getByTestId('rows').innerText())![1]);
    expect(total).toBeGreaterThan(1000);

    // Scroll the grid body to the bottom until the infinite model has loaded and rendered the last row.
    await expect(async () => {
      await page.locator('.ag-body-vertical-scroll-viewport').evaluate((el) => { el.scrollTop = el.scrollHeight; });
      await expect(page.locator(`[row-index="${total - 1}"]`).first()).toBeVisible({ timeout: 2_000 });
    }).toPass({ timeout: 30_000 });

    // The summary row is pinned to the bottom; its label sits in the pinned-left identity column and says prices are
    // face-weighted and the other averages gross |MV|-weighted (#191, #459; a freshly seeded catalog).
    await expect(page.locator('.summary-row').getByText('Total · face/|MV|-wtd', { exact: true })).toBeVisible();
    await expect(page.locator('.summary-row .wavg').first()).toBeVisible(); // Risk shows weighted columns
    expect(errors).toEqual([]);
  });

  test('double-clicking a row opens its daily history: every NYSE session of the seeded window (#629)', async ({ page }) => {
    const errors = watchConsole(page);
    await page.goto('/positions');
    await gridReady(page);
    const history = page.waitForResponse((r) => /\/api\/positions\/\d+\/history/.test(r.url()) && r.status() === 200);
    await page.locator('[row-index="0"] [col-id=deal_name]').first().dblclick();
    const body = await (await history).json();

    const panel = page.getByTestId('position-history');
    await expect(panel).toBeVisible();
    // The seeder's default window: 22 sessions ending at the as-of date, every point a row of the chart.
    const daily = body.points.filter((p: { asOfDate: string }) => p.asOfDate >= body.dailyFrom);
    expect(daily).toHaveLength(22);
    expect(daily[daily.length - 1].asOfDate).toBe(body.asOf);
    await expect(page.getByTestId('history-caption')).toContainText(`22 NYSE sessions · ${body.dailyFrom} → ${body.asOf}`);
    await expect(panel.locator('svg circle')).toHaveCount(22);

    // The month-ends before the window, then close with Esc.
    await page.getByTestId('history-all').click();
    await expect(panel.locator('svg circle')).toHaveCount(body.points.length);
    expect(body.points.length).toBeGreaterThan(40);
    await page.locator('[row-index="0"] [col-id=deal_name]').first().click();
    await page.keyboard.press('Escape');
    await expect(panel).toBeHidden();
    expect(errors).toEqual([]);
  });

  test('every NYSE session of the daily window is an as-of date; latest-only columns read n/a there (#661)', async ({ page }) => {
    const errors = watchConsole(page);
    await page.goto('/positions');
    await gridReady(page);
    const options = await page.getByTestId('as-of').locator('option').allTextContents();
    expect(options).toHaveLength(22); // the seeder's default window
    expect(options[0]).toContain('today');
    expect(options[1]).toContain('prior day');
    expect(options[21]).toContain('daily history');
    await expect(page.getByTestId('older-session-note')).toBeHidden();

    // A mid-window session: the grid answers with every position, its own market values, and OAS as n/a.
    const oldest = options[21].split(' ')[0];
    const query = page.waitForResponse((r) => r.url().endsWith('/api/positions/query') && r.status() === 200);
    await page.getByTestId('as-of').selectOption(oldest);
    expect((await query).request().postDataJSON().asOf).toBe(oldest);
    await gridReady(page);
    await expect(page.getByTestId('older-session-note')).toContainText(`${oldest} is an older session`);
    const oas = page.locator('[row-index="0"]:not(.summary-row) [col-id=oas_bp]').first();
    await expect(oas).toHaveText('n/a');
    await expect(oas).toHaveClass(/unavailable/);
    await expect(page.locator('[row-index="0"]:not(.summary-row) [col-id=market_value]').first()).toHaveText(/\d/);
    await expect(page.getByTestId('live-marks')).toBeDisabled(); // marks are for the latest date only

    // The #630 history chart still opens, ending at the selected session.
    await page.locator('[row-index="0"] [col-id=deal_name]').first().dblclick();
    await expect(page.getByTestId('position-history')).toBeVisible();
    await expect(page.getByTestId('history-caption')).toContainText(oldest);
    expect(errors).toEqual([]);
  });

  test('switching preset re-requests once, with the new columns and nothing else', async ({ page }) => {
    await page.goto('/positions');
    await gridReady(page);
    await page.waitForTimeout(500);
    const q = watchQueries(page);

    await page.getByTestId('preset').selectOption('Surveillance');
    await expect.poll(() => q.finished.length).toBe(1);
    await page.waitForTimeout(800); // nothing else follows
    expect(q.finished.length).toBe(1);
    const body = q.bodies()[0];
    expect(body.startRow).toBe(0);
    expect(body.columns).toContain('cpr_1m');
    expect(body.columns).not.toContain('dv01');
    expect(body.quickFilter).toBeUndefined();
  });

  test('rapid typing in the quick filter results in exactly one completed request', async ({ page }) => {
    await page.goto('/positions');
    await gridReady(page);
    await page.waitForTimeout(500);
    const q = watchQueries(page);

    await page.keyboard.press('/'); // README §9.3: focus the quick filter
    await expect(page.getByTestId('quick-filter')).toBeFocused();
    await page.keyboard.type('clo 2024', { delay: 40 });
    await expect.poll(() => q.finished.length).toBe(1);
    await page.waitForTimeout(1_000);
    expect(q.finished.length).toBe(1);
    expect(q.bodies()[0].quickFilter).toBe('clo 2024');
  });

  test('CSV export downloads the current view from the API', async ({ page }) => {
    await page.goto('/positions');
    await gridReady(page);
    const download = page.waitForEvent('download');
    await page.keyboard.press('Control+Shift+E');
    const file = await download;
    expect(file.suggestedFilename()).toMatch(/^positions-\d{4}-\d{2}-\d{2}\.csv$/);
    const text = await (await file.createReadStream()).toArray().then((c) => Buffer.concat(c).toString('utf8'));
    expect(text.split('\n')[0]).toContain('Deal');
  });

  test('Alt+number switches pages and the theme toggle persists', async ({ page }) => {
    await page.goto('/positions');
    await gridReady(page);
    await page.keyboard.press('Alt+2');
    await expect(page).toHaveURL(/\/funds$/);
    await page.keyboard.press('Alt+1');
    await expect(page).toHaveURL(/\/positions$/);

    const html = page.locator('html');
    const before = await html.getAttribute('data-theme');
    await page.getByTestId('theme-toggle').click();
    await expect(html).not.toHaveAttribute('data-theme', before!);
    await page.reload();
    await expect(html).not.toHaveAttribute('data-theme', before!);
    await page.getByTestId('theme-toggle').click(); // leave it as it was
  });
});
