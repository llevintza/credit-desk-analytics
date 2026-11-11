import AxeBuilder from '@axe-core/playwright';
import { Page, expect, test } from '@playwright/test';

/**
 * #539 (ADR-0029): a signed-out visitor opens "Request a demo account" on the login page and gets the one neutral
 * confirmation. Needs ACCESS_REQUESTS_ENABLED=true on the stack (e2e/docker-compose.e2e.yml).
 *
 * Only one test submits. The per-IP window allows 3 requests an hour, so one submit per run (and one more on the CI
 * retry) stays under it and the 202 can stay strict. The theme tests open and check the form without sending it.
 */
const dir = '../docs/screenshots';

// A visitor: no saved session, whatever the project's storageState.
test.use({ storageState: { cookies: [], origins: [] } });

async function openLogin(page: Page, theme: 'dark' | 'light') {
  await page.goto('/login');
  await page.evaluate((t) => localStorage.setItem('desk.settings', JSON.stringify({ theme: t, palette: 'standard', negatives: 'minus' })), theme);
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
  const link = page.getByTestId('request-demo-link');
  await expect(link).toBeVisible();
  return link;
}

/** Fills the request form, scoped to it: the sign-in card has an Email field too until the swap. */
async function fill(page: Page, email: string) {
  const form = page.getByTestId('request-demo');
  await expect(form).toBeVisible();
  await form.getByLabel('Email').fill(email);
  await form.getByLabel('Name (optional)').fill('E2E visitor');
  await form.getByLabel('Purpose (optional)').fill('Trying the desk.');
  await expect(page.getByTestId('request-purpose-count')).toContainText('484 characters left');
}

for (const theme of ['dark', 'light'] as const) {
  test(`request a demo account: keyboard, axe and screenshots, ${theme}`, async ({ page }) => {
    const link = await openLogin(page, theme);
    await page.screenshot({ path: `${dir}/login-request-link-${theme}.png` });

    // Keyboard only: the link is a real button in the tab order.
    await link.focus();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('request-demo')).toBeVisible();
    await expect(page.getByTestId('privacy-notice')).toContainText('Pending and rejected requests are deleted after 30 days.');

    // Labels, names, ARIA and contrast in this theme; the off-screen honeypot is aria-hidden and out of the tab order.
    const axe = await new AxeBuilder({ page }).include('[data-testid=request-demo]').analyze();
    expect(axe.violations.flatMap((v) => v.nodes.map((n) => `${v.id} ${n.target.join(' ')}: ${n.failureSummary}`))).toEqual([]);

    await fill(page, `e2e-${theme}@example.com`);
    await page.screenshot({ path: `${dir}/request-demo-${theme}.png` });

    // Not sent: back to sign in.
    await page.getByTestId('request-back').click();
    await expect(page.getByTestId('sign-in')).toBeVisible();
  });
}

test('request a demo account: submit, then the one neutral confirmation', async ({ page }) => {
  const link = await openLogin(page, 'dark');
  await link.click();
  await fill(page, `e2e-${Date.now()}@example.com`);

  // The API drops a submit sooner than 3 s after the form rendered (ADR-0029 §3), still with the same 202.
  await page.waitForTimeout(3_100);
  const response = page.waitForResponse((r) => r.url().endsWith('/api/access-requests') && r.request().method() === 'POST');
  await page.getByTestId('request-submit').click();
  expect((await response).status()).toBe(202);
  const confirmation = page.getByTestId('request-confirmation');
  await expect(confirmation).toHaveText("Thanks. If this address can be given access, you'll hear back from the site owner.");
  await expect(page.getByTestId('request-submit')).toHaveCount(0);
  await page.screenshot({ path: `${dir}/request-demo-sent-dark.png` });

  // The same confirmation in the light theme without a second submit: switch the theme attribute in place.
  await page.evaluate(() => (document.documentElement.dataset['theme'] = 'light'));
  await expect(confirmation).toBeVisible();
  await page.screenshot({ path: `${dir}/request-demo-sent-light.png` });

  await page.getByTestId('request-back').click();
  await expect(page.getByTestId('sign-in')).toBeVisible();
});
