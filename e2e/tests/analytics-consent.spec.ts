import AxeBuilder from '@axe-core/playwright';
import { Page, Request } from '@playwright/test';
import { expect, test } from './session';
import { gridReady, watchConsole } from './helpers';

/**
 * #647 (ADR-0034 §2): the GA consent banner and the no-GA-before-consent rule, by network assertion.
 *
 * The stack has no analytics configured (local and CI never hold the ids), so the tests that need GA on stand in for
 * #648's runtime config: `/health` gains `analytics`, `/api/me` gains `analyticsKey`, and `POST /api/analytics/ga`
 * (built in #648) is answered here. Nothing on this stack may reach Umami or any Google host: the Umami sender only
 * sends from the Render or Pages host, and GA only ever goes through our own API.
 */
const dir = '../docs/screenshots';
/** A stand-in pseudonymous key: 16 hex characters, built at run time (low entropy, so never mistaken for a secret). */
const PSEUDONYM_FIXTURE = '0a'.repeat(8);
const RELAY = '/api/analytics/ga';

interface Traffic { ga: Request[]; external: string[]; }

/** Every request the page makes to the GA relay, and to anything off the app's origin. */
function watchTraffic(page: Page): Traffic {
  const traffic: Traffic = { ga: [], external: [] };
  const origin = new URL(process.env.BASE_URL ?? 'http://localhost:8080').origin;
  page.on('request', (r) => {
    const url = new URL(r.url());
    if (url.pathname === RELAY) traffic.ga.push(r);
    else if (url.origin !== origin && url.protocol.startsWith('http')) traffic.external.push(url.origin);
  });
  return traffic;
}

/** #648's runtime config on this stack: GA on, a Umami website id, and the key on /api/me. */
async function analyticsOn(page: Page): Promise<void> {
  await page.route('**/health', async (route) => {
    const res = await route.fetch();
    const body = { ...(await res.json()), analytics: { umamiWebsiteId: '3f9a2c10-1b2c-4d5e-8f90-a1b2c3d4e5f6', gaEnabled: true } };
    await route.fulfill({ response: res, json: body });
  });
  await page.route('**/api/me', async (route) => {
    const res = await route.fetch();
    if (res.status() !== 200) return route.fulfill({ response: res });
    await route.fulfill({ response: res, json: { ...(await res.json()), analyticsKey: PSEUDONYM_FIXTURE } });
  });
  await page.route(`**${RELAY}`, (route) => route.fulfill({ status: 204 }));
}

/** Labels, names, ARIA and contrast in this theme. */
async function expectNoAxeViolations(page: Page, selector: string) {
  const axe = await new AxeBuilder({ page }).include(selector).analyze();
  expect(axe.violations.flatMap((v) => v.nodes.map((n) => `${v.id} ${n.target.join(' ')}: ${n.failureSummary}`))).toEqual([]);
}

async function setTheme(page: Page, theme: 'dark' | 'light') {
  await page.evaluate((t) => localStorage.setItem('desk.settings', JSON.stringify({ theme: t, palette: 'standard', negatives: 'minus' })), theme);
}

/** The page hides (tab switch, close): the GA batcher's flush point, so a queued event would leave now. */
async function hide(page: Page) {
  await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
}

test.beforeEach(async ({ page }) => {
  // A fresh visitor's choice: no answer stored yet.
  await page.addInitScript(() => {
    if (!sessionStorage.getItem('e2e.consent-reset')) {
      localStorage.removeItem('desk.analytics-consent');
      localStorage.removeItem('desk.ga-client');
      sessionStorage.setItem('e2e.consent-reset', '1');
    }
  });
});

test('with no analytics configured: no banner, no analytics request and no console errors', async ({ page }) => {
  const errors = watchConsole(page);
  const traffic = watchTraffic(page);
  await page.goto('/positions');
  await expect(page.getByTestId('api-state')).toHaveText('API Ready');
  await page.goto('/deals');
  await expect(page.getByTestId('api-state')).toHaveText('API Ready');
  await hide(page);
  await page.waitForTimeout(500);
  await expect(page.getByTestId('consent-banner')).toHaveCount(0);
  expect(traffic.ga).toEqual([]);
  expect(traffic.external).toEqual([]);
  expect(errors).toEqual([]);
});

test('consent flow: nothing goes to GA before Allow, batches after it, and the choice sticks', async ({ page }) => {
  const errors = watchConsole(page);
  const traffic = watchTraffic(page);
  await analyticsOn(page);

  await page.goto('/positions');
  const banner = page.getByTestId('consent-banner');
  await expect(banner).toBeVisible();
  await expect(banner).toContainText('May we send anonymous usage counts to Google Analytics?');
  // Equal choices: both are buttons of the same size.
  const allow = page.getByTestId('consent-allow');
  const decline = page.getByTestId('consent-decline');
  const [a, d] = [await allow.boundingBox(), await decline.boundingBox()];
  expect(Math.abs(a!.width - d!.width)).toBeLessThan(2);
  expect(Math.abs(a!.height - d!.height)).toBeLessThan(1);

  // Route changes and a page hide before any answer: still no GA request at all.
  await page.getByRole('link', { name: /Deals/ }).click();
  await expect(page).toHaveURL(/\/deals$/);
  await page.getByRole('link', { name: /Positions/ }).click();
  await hide(page);
  await page.waitForTimeout(1_000);
  expect(traffic.ga).toEqual([]);

  // Allow: the current page is counted, sent through our own API on the next flush point.
  await allow.click();
  await expect(banner).toHaveCount(0);
  expect(await page.evaluate(() => localStorage.getItem('desk.analytics-consent'))).toBe('granted');
  const sent = page.waitForRequest((r) => new URL(r.url()).pathname === RELAY);
  await hide(page);
  const batch = (await sent).postDataJSON() as { client_id: string; events: { name: string; params: Record<string, unknown> }[] };
  expect(batch.events.map((e) => e.name)).toEqual(['page_view']);
  expect(batch.events[0].params).toMatchObject({ page_title: 'Positions · Credit Desk Analytics' });
  expect(String(batch.events[0].params['page_location'])).toMatch(/\/positions$/);
  expect(batch.client_id).toMatch(/^\d+\.\d+$/);
  // Identity is the server's to add: the browser sends neither the email nor the key.
  expect(JSON.stringify(batch)).not.toContain('@');
  expect(JSON.stringify(batch)).not.toContain(PSEUDONYM_FIXTURE);

  // The choice sticks across a reload.
  await page.reload();
  await expect(page.getByTestId('api-state')).toHaveText('API Ready');
  await expect(banner).toHaveCount(0);

  // Withdrawn from the privacy page: the client id and the GA session go (#665), and nothing more is sent.
  await page.goto('/privacy');
  expect(await page.evaluate(() => sessionStorage.getItem('desk.ga-session'))).not.toBeNull();
  await expect(page.getByTestId('privacy-consent')).toHaveText('Allowed');
  await page.getByTestId('privacy-decline').click();
  await expect(page.getByTestId('privacy-consent')).toHaveText('Declined');
  expect(await page.evaluate(() => localStorage.getItem('desk.ga-client'))).toBeNull();
  expect(await page.evaluate(() => [localStorage, sessionStorage].flatMap((s) => Object.keys(s)).filter((k) => k.startsWith('desk.ga-')))).toEqual([]);
  const before = traffic.ga.length;
  await page.getByTestId('privacy-back').click();
  await expect(page).toHaveURL(/\/positions$/);
  await hide(page);
  await page.waitForTimeout(1_000);
  expect(traffic.ga.length).toBe(before);

  expect(traffic.external).toEqual([]); // no Umami (not the Render or Pages host) and no Google host, ever
  expect(errors).toEqual([]);
});

test('Decline: no GA request, and the banner stays gone', async ({ page }) => {
  const traffic = watchTraffic(page);
  await analyticsOn(page);
  await page.goto('/positions');
  await page.getByTestId('consent-decline').click();
  await expect(page.getByTestId('consent-banner')).toHaveCount(0);
  await page.goto('/deals');
  await hide(page);
  await page.waitForTimeout(1_000);
  expect(traffic.ga).toEqual([]);
  expect(await page.evaluate(() => localStorage.getItem('desk.analytics-consent'))).toBe('denied');
});

for (const theme of ['dark', 'light'] as const) {
  test(`screenshots: consent banner and privacy page, ${theme}`, async ({ page }) => {
    await analyticsOn(page);
    await page.goto('/positions');
    await setTheme(page, theme);
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await expect(page.getByTestId('consent-banner')).toBeVisible();
    await gridReady(page);
    await page.waitForTimeout(400);
    await page.screenshot({ path: `${dir}/consent-banner-${theme}.png` });
    await expectNoAxeViolations(page, '[data-testid=consent-banner]');

    await page.getByTestId('consent-privacy').click();
    await expect(page.getByTestId('privacy-consent')).toHaveText('Not chosen yet');
    await page.screenshot({ path: `${dir}/privacy-${theme}.png` });
    await expectNoAxeViolations(page, '[data-testid=privacy]');
  });
}
