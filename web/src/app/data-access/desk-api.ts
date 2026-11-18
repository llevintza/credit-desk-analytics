import { HttpClient, HttpDownloadProgressEvent, HttpEventType, HttpResponse } from '@angular/common/http';
import { DestroyRef, Injectable, inject } from '@angular/core';
import { Observable, defer, filter, finalize, map, shareReplay } from 'rxjs';
import type { Tokens } from '../core/token.store';
import {
  AsOf, CatalogColumn, DealDetail, DealList, FundPerformance, FundRange, GridBlock, GridRequest, Health, InsightSource, InsightsResult, MarkTotals, Me, Portfolio,
  PositionHistory, Preset,
  PresetState, RequestInfo, UsageReport,
} from './api.types';

/** A positions request in flight: when it started, and whether another one ran at the same time. */
interface InFlight { started: number; overlapped: boolean; }

/**
 * The typed Desk API client (README §9.4): the only place that knows URLs, all root-relative. apiBaseInterceptor
 * points them at the API's origin and authInterceptor adds the bearer token (ADR-0024).
 */
@Injectable({ providedIn: 'root' })
export class DeskApi {
  private readonly http = inject(HttpClient);
  /** Resource timings of positions requests that no response has claimed yet (README §10 status bar bytes). */
  private timings: PerformanceResourceTiming[] = [];
  private readonly inFlight = new Set<InFlight>();
  private readonly observer = this.observeTimings();

  /** The SPA's startup probe (#689): `/health`'s body on an `/api` path, which content blockers let through. */
  health(): Observable<Health> {
    return this.http.get<Health>('/api/health');
  }

  login(email: string, password: string): Observable<Tokens> {
    return this.http.post<Tokens>('/api/auth/login', { email, password });
  }

  logout(): Observable<void> {
    return this.http.post<void>('/api/auth/logout', null);
  }

  me(): Observable<Me> {
    return this.http.get<Me>('/api/me');
  }

  asOf(): Observable<AsOf> {
    return this.http.get<AsOf>('/api/meta/as-of');
  }

  /** The catalog only changes with a reseed: fetched once per session (client-side cache-first, README §7.2). */
  private columns$?: Observable<CatalogColumn[]>;

  columns(): Observable<CatalogColumn[]> {
    this.columns$ ??= this.http.get<CatalogColumn[]>('/api/meta/columns').pipe(shareReplay({ bufferSize: 1, refCount: false }));
    return this.columns$;
  }

  portfolios(): Observable<Portfolio[]> {
    return this.http.get<Portfolio[]>('/api/meta/portfolios');
  }

  presets(page: string): Observable<Preset[]> {
    return this.http.get<Preset[]>(`/api/presets/${encodeURIComponent(page)}`);
  }

  savePreset(page: string, name: string, state: PresetState): Observable<void> {
    return this.http.put<void>(`/api/presets/${encodeURIComponent(page)}`, { name, state });
  }

  deletePreset(page: string, name: string): Observable<void> {
    return this.http.delete<void>(`/api/presets/${encodeURIComponent(page)}`, { params: { name } });
  }

  /** P2 fund performance for a range (CUSTOM takes from/to as yyyy-MM-dd). */
  fundPerformance(fundId: number, range: FundRange, from?: string, to?: string): Observable<FundPerformance> {
    const params: Record<string, string> = { range };
    if (range === 'CUSTOM' && from && to) Object.assign(params, { from, to });
    return this.http.get<FundPerformance>(`/api/funds/${fundId}/performance`, { params });
  }

  /**
   * P3: one source's grids for an as-of date and portfolios (empty = every entitled one). `grid` asks for a single
   * grid (naive mode, the Performance Lab comparison).
   */
  insights(source: InsightSource, asOf: string | null, portfolioIds: number[], grid?: string): Observable<InsightsResult> {
    const params: Record<string, string> = {};
    if (asOf) params['asOf'] = asOf;
    if (portfolioIds.length) params['portfolioIds'] = portfolioIds.join(',');
    if (grid) params['grid'] = grid;
    return this.http.get<InsightsResult>(`/api/insights/${source}`, { params });
  }

  /** P4: every deal with its representative bond and the scope's holdings (empty portfolioIds = every entitled one). */
  deals(asOf: string | null, portfolioIds: number[]): Observable<DealList> {
    return this.http.get<DealList>('/api/deals', { params: DeskApi.scopeParams(asOf, portfolioIds) });
  }

  /** P4: one deal's capital structure, surveillance trend and the scope's positions in it. */
  deal(dealId: number, asOf: string | null, portfolioIds: number[]): Observable<DealDetail> {
    return this.http.get<DealDetail>(`/api/deals/${dealId}`, { params: DeskApi.scopeParams(asOf, portfolioIds) });
  }

  /** #629: one position's daily-session and month-end history up to the as-of date (null = the latest). */
  positionHistory(positionId: number, asOf: string | null): Observable<PositionHistory> {
    return this.http.get<PositionHistory>(`/api/positions/${positionId}/history`, { params: asOf ? { asOf } : {} });
  }

  /** Admin: requests per user per day, cache hit ratio and the slowest requests of the last `days` UTC days. */
  usage(days: number): Observable<UsageReport> {
    return this.http.get<UsageReport>('/api/admin/usage', { params: { days } });
  }

  /** Admin: drops the server's cached reference data and grid blocks (after a manual reseed). */
  clearCache(): Observable<void> {
    return this.http.post<void>('/api/admin/cache/clear', null);
  }

  private static scopeParams(asOf: string | null, portfolioIds: number[]): Record<string, string> {
    const params: Record<string, string> = {};
    if (asOf) params['asOf'] = asOf;
    if (portfolioIds.length) params['portfolioIds'] = portfolioIds.join(',');
    return params;
  }

  /** One grid block, with what the status bar needs from the response headers and the resource timing. */
  positions(request: GridRequest): Observable<{ block: GridBlock; info: RequestInfo }> {
    return defer(() => {
      const mine: InFlight = { started: performance.now(), overlapped: this.inFlight.size > 0 };
      for (const other of this.inFlight) other.overlapped = true;
      this.inFlight.add(mine);
      return this.http.post<GridBlock>(DeskApi.positionsUrl, request, { observe: 'response' }).pipe(
        map((res: HttpResponse<GridBlock>) => ({ block: res.body!, info: { ...DeskApi.info(res, mine.started), ...this.claimBytes(mine) } })),
        finalize(() => this.inFlight.delete(mine)),
      );
    });
  }

  /**
   * P6: the intraday mark stream (README §6 P6, ADR-0015) as its response text so far, re-emitted as each chunk
   * arrives. Read with fetch through HttpClient, not EventSource, so the interceptors add the bearer token and
   * refresh it on a 401 like any other call (ADR-0024). Completes when the server ends the stream; unsubscribing
   * aborts it. `lastEventId` resumes after that seq.
   */
  markStream(portfolioIds: number[], lastEventId: number | null): Observable<string> {
    const params: Record<string, string> = {};
    if (portfolioIds.length) params['portfolioIds'] = portfolioIds.join(',');
    if (lastEventId !== null) params['lastEventId'] = String(lastEventId);
    return this.http.get('/api/marks/stream', { params, observe: 'events', reportProgress: true, responseType: 'text' }).pipe(
      filter((e): e is HttpDownloadProgressEvent => e.type === HttpEventType.DownloadProgress),
      map((e) => e.partialText ?? ''),
    );
  }

  /** P6: the view's price and spread totals with the intraday marks applied (same body as a positions block). */
  markTotals(request: Omit<GridRequest, 'startRow' | 'endRow'>): Observable<MarkTotals> {
    return this.http.post<MarkTotals>('/api/marks/totals', { ...request, startRow: 0, endRow: 0 });
  }

  /** The streamed CSV export as a file (README §6 P1: from the API, not the browser cache). */
  exportPositions(request: Omit<GridRequest, 'startRow' | 'endRow'>): Observable<Blob> {
    return this.http.post('/api/positions/export', { ...request, startRow: 0, endRow: 0 }, { responseType: 'blob' });
  }

  static readonly positionsUrl = '/api/positions/query';

  /** Request time, cache status and server time, from the response headers. */
  static info(res: HttpResponse<unknown>, started: number): RequestInfo {
    const cache = res.headers.get('X-Cache');
    const timing = /total;dur=([\d.]+)/.exec(res.headers.get('Server-Timing') ?? '');
    return {
      ms: Math.round(performance.now() - started),
      cache: cache === 'HIT' || cache === 'MISS' ? cache : null,
      serverMs: timing ? Number(timing[1]) : null,
      bytes: null,
    };
  }

  /**
   * Compressed bytes from the browser's resource timing, read through an observer, so the page-wide timing buffer
   * is neither cleared nor resized. Each entry goes to one response: the earliest unclaimed one that started after
   * the request did. Every block has the same URL, so when blocks overlap the entry may be a sibling's and the
   * bytes are marked approximate.
   */
  private claimBytes(mine: InFlight): Pick<RequestInfo, 'bytes' | 'bytesApprox'> {
    this.keep(this.observer?.takeRecords() ?? []);
    // Entries older than every live request are dropped; others may be claimed by an overlapping block, which is
    // then marked approximate.
    const oldest = Math.min(...[...this.inFlight].map((r) => r.started));
    const live = this.timings.filter((e) => e.startTime >= oldest).sort((a, b) => a.startTime - b.startTime);
    const i = live.findIndex((e) => e.startTime >= mine.started);
    const entry = i < 0 ? null : live.splice(i, 1)[0];
    this.timings = live;
    if (!entry || entry.encodedBodySize <= 0) return { bytes: null };
    return mine.overlapped ? { bytes: entry.encodedBodySize, bytesApprox: true } : { bytes: entry.encodedBodySize };
  }

  private keep(entries: PerformanceEntryList): void {
    if (this.inFlight.size === 0) return; // no request could claim them (a late aborted block, a direct fetch)
    for (const e of entries as PerformanceResourceTiming[]) {
      // A non-2xx response (a 429 before its retry) is no block's body, where the browser reports the status.
      const status = e.responseStatus;
      if (e.name.endsWith(DeskApi.positionsUrl) && !(status && (status < 200 || status >= 300))) this.timings.push(e);
    }
  }

  private observeTimings(): PerformanceObserver | null {
    if (typeof PerformanceObserver !== 'function') return null;
    const observer = new PerformanceObserver((list) => this.keep(list.getEntries()));
    observer.observe({ entryTypes: ['resource'] });
    inject(DestroyRef).onDestroy(() => observer.disconnect());
    return observer;
  }
}
