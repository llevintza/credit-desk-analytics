import { Injectable, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Observable, catchError, defer, map, of, retry, throwError, timer } from 'rxjs';
import { DeskApi } from '../data-access/desk-api';
import { AnalyticsConfig, analyticsConfig } from './analytics/analytics.model';

export type ApiState =
  | { kind: 'waking'; attempt: number }
  | { kind: 'ready'; version: string; maintenance: boolean }
  | { kind: 'unreachable' }
  /** #689: the browser or an extension refused the request before it left; retrying won't help. */
  | { kind: 'blocked' };

/** Why the poll gave up early: every recent attempt was refused by the browser itself (#689). */
class ProbeBlocked extends Error {}

/**
 * Reads the static `/api/health` probe (never touches the database; the same body as `/health`, on a path content
 * blockers leave alone, #689). The free Render instance can take 30–60 s to cold-start (README §13.2), so it retries
 * every 2 s for up to ~90 s, reporting each attempt for the progress UI.
 *
 * A cold start is slow or answers 502/503. A request the browser or an extension blocks fails at once with status 0
 * and no response, so {@link blockedAfter} such fast failures in a row (with the browser online) end the poll as
 * `blocked` within a few seconds instead of running the whole bar.
 */
@Injectable({ providedIn: 'root' })
export class HealthService {
  private readonly api = inject(DeskApi);
  static readonly retryEveryMs = 2000;
  static readonly maxAttempts = 45;
  /** Consecutive fast network errors (status 0) that mean blocked, not waking: ~4 s at the 2 s interval. */
  static readonly blockedAfter = 3;
  /** A status-0 failure faster than this never left the browser; a cold start's queued request takes far longer. */
  static readonly fastFailMs = 500;
  /** ADR-0034's runtime analytics config from the last ready answer; undefined until /api/health has answered. */
  readonly analytics = signal<AnalyticsConfig | undefined>(undefined);

  state(): Observable<ApiState> {
    return new Observable<ApiState>((subscriber) => {
      let attempt = 0;
      let fastFailures = 0;
      subscriber.next({ kind: 'waking', attempt });
      const probe = defer(() => {
        const started = Date.now();
        return this.api.health().pipe(
          catchError((e: unknown) => {
            fastFailures = HealthService.refusedByBrowser(e, Date.now() - started) ? fastFailures + 1 : 0;
            return throwError(() => e);
          }),
        );
      });
      const poll = probe.pipe(
        retry({
          count: HealthService.maxAttempts,
          delay: () => {
            if (fastFailures >= HealthService.blockedAfter) return throwError(() => new ProbeBlocked());
            subscriber.next({ kind: 'waking', attempt: ++attempt });
            return timer(HealthService.retryEveryMs);
          },
        }),
        map((h): ApiState => {
          this.analytics.set(analyticsConfig(h.analytics));
          return { kind: 'ready', version: h.version, maintenance: h.maintenance === true };
        }),
        catchError((e: unknown) => of<ApiState>(e instanceof ProbeBlocked ? { kind: 'blocked' } : { kind: 'unreachable' })),
        // eslint-disable-next-line desk/no-unmanaged-subscribe -- inner subscribe of a `new Observable` factory: the teardown below unsubscribes when the consumer does (ADR-0010).
      ).subscribe(subscriber);
      return () => poll.unsubscribe();
    });
  }

  /**
   * A network error (status 0, no response) that came back faster than {@link fastFailMs} while the browser says it
   * is online. Offline is its own case: the bar keeps waiting for the connection to come back.
   */
  private static refusedByBrowser(e: unknown, elapsedMs: number): boolean {
    return e instanceof HttpErrorResponse && e.status === 0 && elapsedMs < HealthService.fastFailMs && navigator.onLine !== false;
  }
}
