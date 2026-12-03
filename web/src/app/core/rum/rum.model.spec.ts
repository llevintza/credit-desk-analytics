import {
  DEFAULT_RUM_APP,
  DROPPED_KEYS,
  escapeRegExp,
  newSessionId,
  propagationTargets,
  rumSettings,
  scrubItem,
  scrubText,
  scrubUrl,
} from './rum.model';

const API = 'https://api.example.test';
const PAGES = 'https://pages.example.test';

describe('RUM settings (#697)', () => {
  it('is off when the collector URL is unset, blank or unusable', () => {
    expect(rumSettings('', '')).toBeNull();
    expect(rumSettings('   ', 'app')).toBeNull();
    expect(rumSettings(undefined as unknown as string, '')).toBeNull();
    expect(rumSettings('not a url', '')).toBeNull();
    expect(rumSettings('http://collector.example.test/collect/k', '')).toBeNull(); // plain http off loopback
    expect(rumSettings('https://u:p@collector.example.test/collect/k', '')).toBeNull(); // credentials in the URL
    expect(rumSettings('ftp://collector.example.test/', '')).toBeNull();
  });

  it('takes an https collector, keeps its origin for the CSP and defaults the app name', () => {
    expect(rumSettings(' https://collector.example.test/collect/abc ', '')).toEqual({
      url: 'https://collector.example.test/collect/abc',
      origin: 'https://collector.example.test',
      app: DEFAULT_RUM_APP,
    });
    expect(rumSettings('https://collector.example.test:8443/c', ' my.app ')?.app).toBe('my.app');
    expect(rumSettings('https://collector.example.test:8443/c', '')?.origin).toBe(
      'https://collector.example.test:8443',
    );
    expect(
      rumSettings('https://collector.example.test/c', undefined as unknown as string)?.app,
    ).toBe(DEFAULT_RUM_APP);
  });

  it('allows plain http only for a loopback collector (the local e2e fake)', () => {
    expect(rumSettings('http://localhost:4319/collect', '')?.origin).toBe('http://localhost:4319');
    expect(rumSettings('http://127.0.0.1:4319/collect', '')).not.toBeNull();
    expect(rumSettings('http://localhost.example.test/collect', '')).toBeNull();
  });
});

describe('trace-header targets (A-705-2)', () => {
  const matches = (targets: RegExp[], url: string) => targets.some((r) => r.test(url));

  it('targets only the API origin when it is cross-origin (Pages)', () => {
    const t = propagationTargets(API, PAGES);
    expect(t).toHaveLength(1);
    expect(matches(t, `${API}/api/positions/query`)).toBe(true);
    expect(matches(t, `${API}/health`)).toBe(true);
    expect(matches(t, API)).toBe(true);
    expect(matches(t, `${API}?x=1`)).toBe(true);
    expect(matches(t, `${PAGES}/api/me`)).toBe(false);
    expect(matches(t, 'https://gateway.umami.is/api/send')).toBe(false);
    expect(matches(t, 'https://collector.example.test/collect')).toBe(false);
  });

  it('is anchored: look-alike hosts, other ports and the origin inside another URL never match', () => {
    const t = propagationTargets(API, PAGES);
    expect(matches(t, 'https://api.example.test.evil.test/api/me')).toBe(false);
    expect(matches(t, 'https://api.example.test:8443/api/me')).toBe(false);
    expect(matches(t, 'https://apixexample.test/api/me')).toBe(false);
    expect(matches(t, `https://evil.test/?u=${API}/api/me`)).toBe(false);
    expect(matches(t, `http://api.example.test/api/me`)).toBe(false);
  });

  it('targets the page origin when the API is same-origin (the API-served copy)', () => {
    const t = propagationTargets('', API);
    expect(matches(t, `${API}/api/me`)).toBe(true);
    expect(matches(t, `${PAGES}/api/me`)).toBe(false);
  });

  it('escapes every RegExp metacharacter', () => {
    expect(
      new RegExp(`^${escapeRegExp('a.b*c+?^$(){}|[]\\/-')}$`).test('a.b*c+?^$(){}|[]\\/-'),
    ).toBe(true);
  });
});

describe('scrubbing (#697 privacy)', () => {
  it('drops query strings and fragments and replaces ids in paths', () => {
    expect(scrubUrl(`${API}/api/deals/42?portfolio=7#x`)).toBe(`${API}/api/deals/:id`);
    expect(scrubUrl('/api/positions/123456/history?from=2026-01-01')).toBe(
      '/api/positions/:id/history',
    );
    expect(scrubUrl('/api/admin/access-requests/9/approve')).toBe(
      '/api/admin/access-requests/:id/approve',
    );
    expect(scrubUrl(`${PAGES}/credit-desk-analytics/deals?id=5`)).toBe(
      `${PAGES}/credit-desk-analytics/deals`,
    );
    expect(scrubUrl('/api/users/someone@example.test/x')).toBe('/api/users/:id/x');
    expect(scrubUrl('/api/users/someone%40example.test')).toBe('/api/users/:id');
  });

  it('keeps file names, so stack frames still map to chunks', () => {
    expect(scrubUrl(`${PAGES}/main-U7AWOK7W.js?v=1`)).toBe(`${PAGES}/main-U7AWOK7W.js`);
    expect(scrubUrl('/chunk-DP4MP-Du.js')).toBe('/chunk-DP4MP-Du.js');
  });

  it('falls back to cutting the query when a URL does not parse', () => {
    expect(scrubUrl('http://[bad/x?y=1')).toBe('http://[bad/x');
  });

  it('removes addresses and scrubs URLs inside free text', () => {
    expect(scrubText('Sign-in failed for jane.doe+x@example.test, retry')).toBe(
      'Sign-in failed for [email], retry',
    );
    expect(
      scrubText(
        `Http failure response for ${API}/api/deals/42?portfolio=FUND-1&email=a@b.test: 500 Internal`,
      ),
    ).toBe(`Http failure response for ${API}/api/deals/:id: 500 Internal`);
    expect(scrubText('/api/deals/42?x=1')).toBe('/api/deals/:id');
    expect(scrubText('GET "/api/deals/7#f" failed (href=/deals?id=3).')).toBe(
      'GET "/api/deals/:id" failed (href=/deals).',
    );
    expect(scrubText('as of 1/2/2026, a / b')).toBe('as of 1/2/2026, a / b');
    expect(scrubText('plain text with 42 numbers')).toBe('plain text with 42 numbers');
  });

  it('scrubs a whole Faro item: page URL to the route template, no user, no User-Agent, no session flag', () => {
    const item = {
      type: 'exception',
      payload: {
        type: 'Error',
        value: `boom at ${API}/api/deals/42?q=1 for a@b.test`,
        stacktrace: {
          frames: [{ filename: `${PAGES}/main-ABC123.js?x`, function: 'f', lineno: 1, colno: 2 }],
        },
      },
      meta: {
        page: { url: `${PAGES}/credit-desk-analytics/deals?id=42#row`, id: 'p' },
        browser: { name: 'Chrome', userAgent: 'Mozilla/5.0 (secret)', mobile: false },
        user: { email: 'a@b.test', id: 'u1' },
        session: { id: 'abc', attributes: { isSampled: 'true' } },
        view: { name: '/deals' },
      },
    };
    const original = structuredClone(item);
    const out = scrubItem(item, `${PAGES}/credit-desk-analytics/deals`);

    expect(item).toEqual(original); // never mutated
    expect(out.meta.page).toEqual({ url: `${PAGES}/credit-desk-analytics/deals`, id: 'p' });
    expect(out.meta).not.toHaveProperty('user');
    expect(out.meta['browser']).toEqual({ name: 'Chrome', mobile: false });
    expect(out.meta['session']).toEqual({ id: 'abc', attributes: {} });
    expect(out.payload.value).toBe(`boom at ${API}/api/deals/:id for [email]`);
    expect(out.payload.stacktrace.frames[0].filename).toBe(`${PAGES}/main-ABC123.js`);
    expect(JSON.stringify(out)).not.toMatch(/a@b\.test|secret|\?q=|#row/);
  });

  it('filters OTLP span attributes by key and scrubs their values', () => {
    const attr = (key: string, v: string) => ({ key, value: { stringValue: v } });
    const item = {
      type: 'trace',
      payload: {
        resourceSpans: [
          {
            resource: {
              attributes: [
                attr('service.name', 'levisoft.creditdesk.web'),
                attr('user_agent.original', 'Mozilla/5.0'),
                attr('process.runtime.version', 'Mozilla/5.0'),
              ],
            },
            scopeSpans: [
              {
                spans: [
                  {
                    name: 'HTTP POST',
                    attributes: [
                      attr('http.url', `${API}/api/positions/query?portfolio=7`),
                      attr('url.full', `${API}/api/deals/42`),
                      attr('http.user_agent', 'Mozilla/5.0'),
                      attr('user.email', 'a@b.test'),
                      attr('session.id', 'abc'),
                      { key: 'http.status_code', value: { intValue: 200 } },
                    ],
                  },
                ],
              },
            ],
          },
        ],
      },
      meta: {},
    };
    const out = scrubItem(item, 'x');
    const keys = (a: { key: string }[]) => a.map((x) => x.key);
    const rs = out.payload.resourceSpans[0];
    expect(keys(rs.resource.attributes)).toEqual(['service.name']);
    const span = rs.scopeSpans[0].spans[0];
    expect(keys(span.attributes)).toEqual([
      'http.url',
      'url.full',
      'session.id',
      'http.status_code',
    ]);
    expect(span.attributes[0].value).toEqual({ stringValue: `${API}/api/positions/query` });
    expect(span.attributes[1].value).toEqual({ stringValue: `${API}/api/deals/:id` });
    expect(out.meta).toEqual({}); // no page meta: nothing added
  });

  it('drops every listed key and leaves numbers, booleans and nulls alone', () => {
    const meta: Record<string, unknown> = {};
    for (const k of DROPPED_KEYS) meta[k] = 'x';
    const out = scrubItem(
      { type: 'measurement', payload: { values: { lcp: 1.5, cls: 0 }, ok: true, n: null }, meta },
      'p',
    );
    expect(out.meta).toEqual({});
    expect(out.payload).toEqual({ values: { lcp: 1.5, cls: 0 }, ok: true, n: null });
  });
});

describe('in-memory session id', () => {
  it('is 32 hex characters from the random source, fresh each call', () => {
    expect(newSessionId((a) => a.fill(171))).toBe('ab'.repeat(16));
    const a = newSessionId();
    expect(a).toMatch(/^[0-9a-f]{32}$/);
    expect(newSessionId()).not.toBe(a);
  });
});
