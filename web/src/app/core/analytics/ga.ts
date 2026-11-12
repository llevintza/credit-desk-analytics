/**
 * ADR-0034 A2: GA4 without gtag. After consent the SPA batches events and posts them to its own API, which adds
 * `user_id`, the country and the device family and forwards them to the Measurement Protocol with the API secret
 * (#648). The body is the Measurement Protocol's own shape, so the API can forward it after adding those fields.
 */
export const GA_RELAY_URL = '/api/analytics/ga';
/** Google's per-request limit; the API takes no more either. */
export const GA_MAX_EVENTS = 25;
export const GA_FLUSH_MS = 30_000;
/** GA's default: a session ends after 30 idle minutes. */
export const GA_SESSION_IDLE_MS = 30 * 60_000;
export const GA_SESSION_KEY = 'desk.ga-session';

export type GaParams = Record<string, string | number>;
export interface GaEvent {
  name: string;
  params: GaParams;
}
export interface GaBatch {
  client_id: string;
  events: GaEvent[];
}

/** Where a session came from: the referring origin only, and the landing URL's campaign tags (ADR-0034 §2). */
export function landingAttribution(referrer: string, ownOrigin: string, search: string): GaParams {
  const out: GaParams = {};
  try {
    const origin = referrer ? new URL(referrer).origin : '';
    if (origin && origin !== ownOrigin && origin !== 'null') out['page_referrer'] = origin;
  } catch {
    // Not a URL: no referrer.
  }
  const query = new URLSearchParams(search);
  for (const k of ['utm_source', 'utm_medium', 'utm_campaign']) {
    const v = query.get(k)?.trim().slice(0, 100);
    if (v) out[k] = v;
  }
  return out;
}

export interface GaDeps {
  post: (batch: GaBatch, keepalive: boolean) => void;
  clientId: () => string;
  now: () => number;
  storage: Pick<Storage, 'getItem' | 'setItem'> | null;
  setTimer: (fn: () => void, ms: number) => unknown;
  clearTimer: (handle: unknown) => void;
}

/**
 * Collects GA events and sends at most 25 per call, once per 30 s or when the page hides. Each event carries
 * `session_id` and `engagement_time_msec` (the Measurement Protocol needs both for engagement reports); the first
 * page view of a session also carries the landing attribution.
 */
export class GaBatcher {
  private queue: GaEvent[] = [];
  private timer: unknown = null;
  private lastAt: number;
  /** A session started and its first page view hasn't been queued yet. */
  private attributionDue = false;

  constructor(
    private readonly deps: GaDeps,
    private readonly attribution: GaParams,
  ) {
    this.lastAt = deps.now();
  }

  add(name: string, params: GaParams = {}): void {
    const now = this.deps.now();
    const session = this.session(now);
    const engaged = Math.min(Math.max(now - this.lastAt, 1), GA_SESSION_IDLE_MS);
    this.lastAt = now;
    let extra: GaParams = {};
    if (name === 'page_view' && this.attributionDue) {
      extra = this.attribution;
      this.attributionDue = false;
    }
    this.queue = [
      ...this.queue,
      { name, params: { ...params, ...extra, session_id: session, engagement_time_msec: engaged } },
    ];
    if (this.queue.length >= GA_MAX_EVENTS) this.flush(false);
    else this.timer ??= this.deps.setTimer(() => this.flush(false), GA_FLUSH_MS);
  }

  flush(keepalive: boolean): void {
    this.stopTimer();
    while (this.queue.length) {
      const events = this.queue.slice(0, GA_MAX_EVENTS);
      this.queue = this.queue.slice(GA_MAX_EVENTS);
      this.deps.post({ client_id: this.deps.clientId(), events }, keepalive);
    }
  }

  /** Consent withdrawn or signed out: drop what was not sent. */
  clear(): void {
    this.stopTimer();
    this.queue = [];
  }

  private stopTimer(): void {
    if (this.timer !== null) this.deps.clearTimer(this.timer);
    this.timer = null;
  }

  /** The tab's GA session id, renewed after 30 idle minutes; kept in sessionStorage so a reload stays in it. */
  private session(now: number): number {
    const saved = this.readSession();
    const fresh = !saved || now - saved.last > GA_SESSION_IDLE_MS;
    const id = fresh ? Math.floor(now / 1000) : saved.id;
    if (fresh) this.attributionDue = true;
    try {
      this.deps.storage?.setItem(GA_SESSION_KEY, JSON.stringify({ id, last: now }));
    } catch {
      // Blocked storage: the next event starts a new session, which GA tolerates.
    }
    return id;
  }

  private readSession(): { id: number; last: number } | null {
    try {
      const raw = JSON.parse(this.deps.storage?.getItem(GA_SESSION_KEY) ?? 'null') as {
        id?: unknown;
        last?: unknown;
      } | null;
      return raw && typeof raw.id === 'number' && typeof raw.last === 'number'
        ? { id: raw.id, last: raw.last }
        : null;
    } catch {
      return null;
    }
  }
}
