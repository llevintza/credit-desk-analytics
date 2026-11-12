import { TestBed } from '@angular/core/testing';
import { CONSENT_KEY, ConsentStore, GA_CLIENT_KEY } from './consent.store';
import { GA_SESSION_KEY } from './ga';

describe('ConsentStore (ADR-0034 §2)', () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
  });
  afterEach(() => vi.restoreAllMocks());

  it('starts unanswered, and remembers the choice in localStorage', () => {
    const store = TestBed.inject(ConsentStore);
    expect(store.consent()).toBeNull();
    store.set('granted');
    expect(store.consent()).toBe('granted');
    expect(localStorage.getItem(CONSENT_KEY)).toBe('granted');
  });

  it('reads a saved choice and ignores anything else', () => {
    localStorage.setItem(CONSENT_KEY, 'denied');
    expect(TestBed.inject(ConsentStore).consent()).toBe('denied');
    TestBed.resetTestingModule();
    localStorage.setItem(CONSENT_KEY, 'maybe');
    expect(TestBed.inject(ConsentStore).consent()).toBeNull();
  });

  it('creates one client id, keeps it, and deletes it on Decline', () => {
    const store = TestBed.inject(ConsentStore);
    const id = store.clientId();
    expect(id).toMatch(/^\d+\.\d+$/);
    expect(store.clientId()).toBe(id);
    store.set('denied');
    expect(localStorage.getItem(GA_CLIENT_KEY)).toBeNull();
  });

  it('Decline after Allow clears every GA key, and leaves other session keys alone (#665)', () => {
    const store = TestBed.inject(ConsentStore);
    store.set('granted');
    store.clientId();
    sessionStorage.setItem(GA_SESSION_KEY, JSON.stringify({ id: 1, last: 2 }));
    sessionStorage.setItem('e2e.other', 'kept');
    store.set('denied');
    expect(store.consent()).toBe('denied');
    expect(localStorage.getItem(CONSENT_KEY)).toBe('denied');
    expect(localStorage.getItem(GA_CLIENT_KEY)).toBeNull();
    const gaKeys = [localStorage, sessionStorage].flatMap((s) =>
      Array.from({ length: s.length }, (_, i) => s.key(i)).filter((k) => k?.startsWith('desk.ga-')),
    );
    expect(gaKeys).toEqual([]);
    expect(sessionStorage.getItem('e2e.other')).toBe('kept');
  });

  it('Decline still lands when removing from storage throws (#665)', () => {
    const store = TestBed.inject(ConsentStore);
    store.set('granted');
    const remove = vi.spyOn(Storage.prototype, 'removeItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    expect(() => store.set('denied')).not.toThrow();
    expect(store.consent()).toBe('denied');
    expect(remove).toHaveBeenCalledWith(GA_CLIENT_KEY);
    expect(remove).toHaveBeenCalledWith(GA_SESSION_KEY);
  });

  it('Decline still lands when sessionStorage itself is blocked (#665)', () => {
    const store = TestBed.inject(ConsentStore);
    vi.spyOn(window, 'sessionStorage', 'get').mockImplementation(() => {
      throw new Error('blocked');
    });
    expect(() => store.set('denied')).not.toThrow();
    expect(store.consent()).toBe('denied');
  });

  it('works with storage blocked', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new Error('blocked'); });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked'); });
    const store = TestBed.inject(ConsentStore);
    expect(store.consent()).toBeNull();
    store.set('granted');
    expect(store.consent()).toBe('granted');
    expect(store.clientId()).toMatch(/^\d+\.\d+$/);
  });
});
