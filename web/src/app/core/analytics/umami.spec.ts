import { UMAMI_SEND_URL, sendUmami, umamiBody } from './umami';

const hit = { website: 'w', hostname: 'h', url: '/credit-desk-analytics/positions', title: 'Positions', id: null };
const env = { language: 'en-US', screen: '1600x900' };

describe('Umami sender (ADR-0034 A1)', () => {
  it('builds a page view with the cda tag, no id, name or referrer', () => {
    expect(JSON.parse(umamiBody(hit, env))).toEqual({
      type: 'event',
      payload: { website: 'w', hostname: 'h', url: '/credit-desk-analytics/positions', title: 'Positions', language: 'en-US', screen: '1600x900', tag: 'cda' },
    });
  });

  it('adds the key, the event name and its data when given', () => {
    const body = JSON.parse(umamiBody({ ...hit, id: '0123456789abcdef', name: 'cda-login', data: { n: 1 } }, env)) as { payload: Record<string, unknown> };
    expect(body.payload).toMatchObject({ id: '0123456789abcdef', name: 'cda-login', data: { n: 1 }, tag: 'cda' });
    expect(body.payload['referrer']).toBeUndefined();
  });

  it('posts with keepalive, no cookies and no referrer, and swallows failures', async () => {
    const fetcher = vi.fn().mockRejectedValue(new Error('offline'));
    sendUmami('{}', fetcher as unknown as typeof fetch);
    await Promise.resolve();
    expect(fetcher).toHaveBeenCalledWith(UMAMI_SEND_URL, expect.objectContaining({
      method: 'POST', body: '{}', keepalive: true, credentials: 'omit', referrerPolicy: 'no-referrer',
    }));
  });
});
