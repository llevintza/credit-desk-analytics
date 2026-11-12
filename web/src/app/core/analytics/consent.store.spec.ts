import { TestBed } from '@angular/core/testing';
import { CONSENT_KEY, ConsentStore, GA_CLIENT_KEY } from './consent.store';

describe('ConsentStore (ADR-0034 §2)', () => {
  beforeEach(() => localStorage.clear());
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
