import { GA_FLUSH_MS, GA_MAX_EVENTS, GA_SESSION_IDLE_MS, GA_SESSION_KEY, GaBatch, GaBatcher, GaDeps, landingAttribution } from './ga';

function memoryStorage(): Storage {
  const m = new Map<string, string>();
  return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v) } as Storage;
}

function setup(attribution = {}, storage: GaDeps['storage'] = memoryStorage()) {
  let now = 1_700_000_000_000;
  const sent: { batch: GaBatch; keepalive: boolean }[] = [];
  const timers: { fn: () => void; ms: number }[] = [];
  const clearTimer = vi.fn();
  const ga = new GaBatcher({
    post: (batch, keepalive) => sent.push({ batch, keepalive }),
    clientId: () => '1.2',
    now: () => now,
    storage,
    setTimer: (fn, ms) => timers.push({ fn, ms }),
    clearTimer,
  }, attribution);
  return { ga, sent, timers, clearTimer, tick: (ms: number) => (now += ms), storage };
}

describe('landingAttribution', () => {
  it('keeps the referring origin only, and the landing utm tags', () => {
    expect(landingAttribution('https://news.example.org/a/b?q=1', 'https://app', '?utm_source=x&utm_medium=y&utm_campaign=z&other=1'))
      .toEqual({ page_referrer: 'https://news.example.org', utm_source: 'x', utm_medium: 'y', utm_campaign: 'z' });
  });

  it('drops a same-origin, empty or malformed referrer and blank tags', () => {
    expect(landingAttribution('https://app/x', 'https://app', '?utm_source=%20')).toEqual({});
    expect(landingAttribution('', 'https://app', '')).toEqual({});
    expect(landingAttribution('not a url', 'https://app', '')).toEqual({});
  });
});

describe('GaBatcher (ADR-0034 A2)', () => {
  it('batches until the 30 s timer, with session_id and engagement_time_msec', () => {
    const { ga, sent, timers, tick } = setup();
    ga.add('page_view', { page_title: 'Positions' });
    tick(2_000);
    ga.add('login');
    expect(sent).toEqual([]);
    expect(timers).toHaveLength(1); // one timer per batch
    expect(timers[0].ms).toBe(GA_FLUSH_MS);
    timers[0].fn();
    expect(sent).toHaveLength(1);
    const [pv, login] = sent[0].batch.events;
    expect(sent[0].batch.client_id).toBe('1.2');
    expect(sent[0].keepalive).toBe(false);
    expect(pv).toEqual({ name: 'page_view', params: { page_title: 'Positions', session_id: 1_700_000_000, engagement_time_msec: 1 } });
    expect(login.params).toEqual({ session_id: 1_700_000_000, engagement_time_msec: 2_000 });
  });

  it('sends at 25 events without waiting, and never more than 25 per call', () => {
    const { ga, sent } = setup();
    for (let i = 0; i < GA_MAX_EVENTS; i++) ga.add('e');
    expect(sent).toHaveLength(1);
    expect(sent[0].batch.events).toHaveLength(GA_MAX_EVENTS);
  });

  it('flushes with keepalive on page hide, and an empty flush sends nothing', () => {
    const { ga, sent, clearTimer } = setup();
    ga.flush(true);
    expect(sent).toEqual([]);
    ga.add('e');
    ga.flush(true);
    expect(sent).toHaveLength(1);
    expect(sent[0].keepalive).toBe(true);
    expect(clearTimer).toHaveBeenCalled();
  });

  it('clear drops what was not sent', () => {
    const { ga, sent } = setup();
    ga.add('e');
    ga.clear();
    ga.flush(false);
    expect(sent).toEqual([]);
  });

  it('puts the attribution on the first page view of a session only, even when an event came first', () => {
    const { ga, sent, tick } = setup({ page_referrer: 'https://r', utm_source: 's' });
    ga.add('login');
    ga.add('page_view');
    ga.add('page_view');
    tick(GA_SESSION_IDLE_MS + 1); // a new session
    ga.add('page_view');
    ga.flush(false);
    const ev = sent[0].batch.events;
    expect(ev[0].params['page_referrer']).toBeUndefined();
    expect(ev[1].params).toMatchObject({ page_referrer: 'https://r', utm_source: 's' });
    expect(ev[2].params['page_referrer']).toBeUndefined();
    expect(ev[3].params).toMatchObject({ page_referrer: 'https://r' });
    expect(ev[3].params['session_id']).not.toBe(ev[0].params['session_id']);
    expect(ev[3].params['engagement_time_msec']).toBe(GA_SESSION_IDLE_MS); // capped
  });

  it('keeps the session across a reload through sessionStorage', () => {
    const storage = memoryStorage();
    const first = setup({}, storage);
    first.ga.add('page_view');
    const second = setup({}, storage);
    second.ga.add('page_view');
    first.ga.flush(false);
    second.ga.flush(false);
    expect(second.sent[0].batch.events[0].params['session_id']).toBe(first.sent[0].batch.events[0].params['session_id']);
  });

  it('survives blocked or corrupt storage', () => {
    const blocked = { getItem: () => { throw new Error('blocked'); }, setItem: () => { throw new Error('blocked'); } };
    const { ga, sent } = setup({}, blocked);
    ga.add('page_view');
    ga.flush(false);
    expect(sent[0].batch.events[0].params['session_id']).toBe(1_700_000_000);

    const corrupt = memoryStorage();
    corrupt.setItem(GA_SESSION_KEY, '{"id":"x"}');
    const c = setup({}, corrupt);
    c.ga.add('page_view');
    c.ga.flush(false);
    expect(c.sent[0].batch.events[0].params['session_id']).toBe(1_700_000_000);

    const none = setup({}, null);
    none.ga.add('page_view');
    none.ga.flush(false);
    expect(none.sent).toHaveLength(1);
  });
});
