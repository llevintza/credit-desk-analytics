import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { HealthService, type ApiState } from './health.service';

describe('HealthService', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('emits waking then ready with the version and maintenance flag', () => {
    const states: ApiState[] = [];
    const sub = TestBed.inject(HealthService).state().subscribe((s) => states.push(s));
    expect(states).toEqual([{ kind: 'waking', attempt: 0 }]);
    TestBed.inject(HttpTestingController).expectOne('/api/health').flush({ status: 'ok', version: 'deadbeef', maintenance: true });
    expect(states.at(-1)).toEqual({ kind: 'ready', version: 'deadbeef', maintenance: true });
    sub.unsubscribe();
  });

  it('defaults maintenance to false', () => {
    const states: ApiState[] = [];
    const sub = TestBed.inject(HealthService).state().subscribe((s) => states.push(s));
    TestBed.inject(HttpTestingController).expectOne('/api/health').flush({ status: 'ok', version: 'v' });
    expect(states.at(-1)).toEqual({ kind: 'ready', version: 'v', maintenance: false });
    sub.unsubscribe();
  });

  it('keeps polling while the server wakes, then reports ready', () => {
    vi.useFakeTimers();
    try {
      const states: ApiState[] = [];
      const sub = TestBed.inject(HealthService).state().subscribe((s) => states.push(s));
      const http = TestBed.inject(HttpTestingController);
      http.expectOne('/api/health').flush('starting', { status: 502, statusText: 'Bad Gateway' });
      expect(states.at(-1)).toEqual({ kind: 'waking', attempt: 1 }); // progress for the login page
      vi.advanceTimersByTime(HealthService.retryEveryMs);
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v2' });
      expect(states.at(-1)).toEqual({ kind: 'ready', version: 'v2', maintenance: false });
      sub.unsubscribe();
    } finally {
      vi.useRealTimers();
    }
  });

  it('gives up as unreachable after the last attempt', () => {
    vi.useFakeTimers();
    try {
      const states: ApiState[] = [];
      const sub = TestBed.inject(HealthService).state().subscribe((s) => states.push(s));
      const http = TestBed.inject(HttpTestingController);
      for (let i = 0; i <= HealthService.maxAttempts; i++) {
        http.expectOne('/api/health').flush('waking', { status: 503, statusText: 'Service Unavailable' });
        vi.advanceTimersByTime(HealthService.retryEveryMs);
      }
      expect(states.at(-1)).toEqual({ kind: 'unreachable' });
      sub.unsubscribe();
    } finally {
      vi.useRealTimers();
    }
  });

  describe('a probe the browser blocks (#689)', () => {
    const blocked = () => new ProgressEvent('error'); // HttpClient's network error: status 0, no response

    function poll() {
      vi.useFakeTimers();
      const states: ApiState[] = [];
      const sub = TestBed.inject(HealthService).state().subscribe((s) => states.push(s));
      return { states, sub, http: TestBed.inject(HttpTestingController) };
    }

    afterEach(() => {
      vi.restoreAllMocks();
      vi.useRealTimers();
    });

    it('stops as blocked after a few fast status-0 failures, within a few seconds', () => {
      const { states, sub, http } = poll();
      const started = Date.now();
      for (let i = 0; i < HealthService.blockedAfter; i++) {
        http.expectOne('/api/health').error(blocked());
        if (i < HealthService.blockedAfter - 1) vi.advanceTimersByTime(HealthService.retryEveryMs);
      }
      expect(states.at(-1)).toEqual({ kind: 'blocked' });
      expect(Date.now() - started).toBeLessThanOrEqual(5000);
      vi.advanceTimersByTime(HealthService.retryEveryMs * 5);
      http.expectNone('/api/health'); // no more attempts
      expect(states.filter((s) => s.kind === 'waking')).toHaveLength(HealthService.blockedAfter);
      sub.unsubscribe();
    });

    it('keeps waking when a status-0 failure took longer than a local refusal', () => {
      const { states, sub, http } = poll();
      for (let i = 0; i < HealthService.blockedAfter + 2; i++) {
        const req = http.expectOne('/api/health');
        vi.advanceTimersByTime(HealthService.fastFailMs); // the request was out on the network
        req.error(blocked());
        vi.advanceTimersByTime(HealthService.retryEveryMs);
      }
      expect(states.at(-1)).toEqual({ kind: 'waking', attempt: HealthService.blockedAfter + 2 });
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v3' });
      expect(states.at(-1)).toEqual({ kind: 'ready', version: 'v3', maintenance: false });
      sub.unsubscribe();
    });

    it('starts the count again after a cold-start answer (502/503 or a timeout is not blocked)', () => {
      const { states, sub, http } = poll();
      for (let round = 0; round < 3; round++) {
        for (let i = 0; i < HealthService.blockedAfter - 1; i++) {
          http.expectOne('/api/health').error(blocked());
          vi.advanceTimersByTime(HealthService.retryEveryMs);
        }
        http.expectOne('/api/health').flush('starting', { status: 502, statusText: 'Bad Gateway' });
        vi.advanceTimersByTime(HealthService.retryEveryMs);
      }
      expect(states.at(-1)?.kind).toBe('waking');
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v4' });
      expect(states.at(-1)).toEqual({ kind: 'ready', version: 'v4', maintenance: false });
      sub.unsubscribe();
    });

    it('keeps waking while the browser is offline', () => {
      vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false);
      const { states, sub, http } = poll();
      for (let i = 0; i < HealthService.blockedAfter + 2; i++) {
        http.expectOne('/api/health').error(blocked());
        vi.advanceTimersByTime(HealthService.retryEveryMs);
      }
      expect(states.at(-1)).toEqual({ kind: 'waking', attempt: HealthService.blockedAfter + 2 });
      http.expectOne('/api/health').flush({ status: 'ok', version: 'v5' });
      expect(states.at(-1)?.kind).toBe('ready');
      sub.unsubscribe();
    });
  });
});
