import { createServer, IncomingMessage, Server, ServerResponse } from 'node:http';
import { Request } from '@playwright/test';
import { expect, test } from './session';
import { watchConsole } from './helpers';

/**
 * #697: frontend RUM on a local stack whose SPA was built with RUM_COLLECTOR_URL, a loopback fake collector that this
 * spec runs itself (opt-in: playwright.config.ts collects it only when RUM_COLLECTOR_URL is set). Calls to the API
 * carry a valid W3C `traceparent` and never `baggage`; a third-party call carries neither; what reaches the
 * collector holds route templates only, and the tab keeps no RUM cookie or storage key.
 */
const collectorUrl = new URL(process.env.RUM_COLLECTOR_URL ?? 'http://localhost:4319/collect');
const TRACEPARENT = /^00-(?!0{32})[0-9a-f]{32}-(?!0{16})[0-9a-f]{16}-0[01]$/;
const THIRD_PARTY = 'https://third-party.example.test/ping';

let server: Server;
const bodies: string[] = [];

function cors(res: ServerResponse): void {
  res.setHeader('Access-Control-Allow-Origin', '*');
  res.setHeader('Access-Control-Allow-Methods', 'POST, OPTIONS');
  res.setHeader('Access-Control-Allow-Headers', '*');
}

test.beforeAll(async () => {
  server = createServer((req: IncomingMessage, res: ServerResponse) => {
    cors(res);
    if (req.method !== 'POST') return void res.writeHead(204).end();
    let body = '';
    req.on('data', (c: Buffer) => (body += c.toString('utf8')));
    req.on('end', () => {
      bodies.push(body);
      res.writeHead(202).end();
    });
  });
  await new Promise<void>((resolve) => server.listen(Number(collectorUrl.port), collectorUrl.hostname, resolve));
});

test.afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

/** The page's /api requests from now on. */
function apiRequests(page: import('@playwright/test').Page): Request[] {
  const seen: Request[] = [];
  page.on('request', (r) => {
    if (new URL(r.url()).pathname.startsWith('/api/')) seen.push(r);
  });
  return seen;
}

test('API calls carry traceparent (never baggage); the collector gets route templates only', async ({ page, context }) => {
  const errors = watchConsole(page);
  const api = apiRequests(page);
  bodies.length = 0;

  await page.goto('/positions?id=42#row');
  await expect(page.getByTestId('api-state')).toHaveText('API Ready');
  // The SDK is a lazy chunk, loaded after the first paint: the boot calls can leave before it patches fetch. Its first
  // item at the collector (the view) says it's running; from then on every API call is traced.
  await expect.poll(() => bodies.length, { timeout: 15_000 }).toBeGreaterThan(0);
  const from = api.length;
  await page.getByRole('link', { name: /Deals/ }).click();
  await expect(page).toHaveURL(/\/deals$/);
  await expect.poll(() => api.length).toBeGreaterThan(from);
  const traced = api.slice(from);

  for (const r of traced) {
    const h = await r.allHeaders();
    expect(h['traceparent'], r.url()).toMatch(TRACEPARENT);
    expect(h['baggage'], r.url()).toBeUndefined();
  }

  // Faro batches its items and the span exporter waits a second: wait for a trace to arrive.
  await expect.poll(() => bodies.some((b) => b.includes('resourceSpans')), { timeout: 15_000 }).toBe(true);
  const sent = bodies.join('\n');
  const { origin } = new URL(page.url());
  expect(sent).toContain(`"url":"${origin}/positions"`);
  expect(sent).toContain(`"url":"${origin}/deals"`);
  expect(sent).not.toMatch(/\?id=42|#row/);
  expect(sent).not.toContain('Mozilla/'); // no User-Agent
  if (process.env.DESK_EMAIL) expect(sent).not.toContain(process.env.DESK_EMAIL);
  // A trace id the API saw is in the browser's spans: one trace from the browser to the API.
  const traceIds = await Promise.all(traced.map(async (r) => (await r.allHeaders())['traceparent']!.split('-')[1]));
  expect(traceIds.some((id) => sent.includes(id))).toBe(true);

  // No RUM cookie or storage key (the app's own refresh token is the one sessionStorage entry it keeps).
  const storage = await page.evaluate(() => [...Object.keys(localStorage), ...Object.keys(sessionStorage)]);
  expect(storage.filter((k) => /faro/i.test(k))).toEqual([]);
  expect((await context.cookies()).map((c) => c.name)).toEqual([]);
  expect(errors).toEqual([]);
});

test.describe('third parties', () => {
  // The app's CSP would refuse the call before it left; let it out so its headers can be read.
  test.use({ bypassCSP: true });

  test('a request to another origin carries no trace context', async ({ page }) => {
    const headers: Record<string, string>[] = [];
    await page.route(THIRD_PARTY, async (route) => {
      headers.push(route.request().headers());
      await route.fulfill({ status: 204, headers: { 'Access-Control-Allow-Origin': '*' } });
    });
    const api = apiRequests(page);
    await page.goto('/positions');
    await expect(page.getByTestId('api-state')).toHaveText('API Ready');
    // RUM is on in this tab: an API call is traced, so the third party's lack of headers isn't RUM being off.
    await expect.poll(async () => (api.length ? (await api.at(-1)!.allHeaders())['traceparent'] : undefined)).toMatch(TRACEPARENT);

    await page.evaluate((url) => fetch(url, { method: 'POST', body: 'x' }).then(() => undefined), THIRD_PARTY);
    expect(headers).toHaveLength(1);
    expect(headers[0]['traceparent']).toBeUndefined();
    expect(headers[0]['tracestate']).toBeUndefined();
    expect(headers[0]['baggage']).toBeUndefined();
  });
});
