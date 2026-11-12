import { HttpClient } from '@angular/common/http';
import {
  DOCUMENT,
  DestroyRef,
  Injectable,
  InjectionToken,
  computed,
  effect,
  inject,
  untracked,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router } from '@angular/router';
import { filter } from 'rxjs';
import { AuthService } from '../auth.service';
import { HealthService } from '../health.service';
import {
  AnalyticsEvent,
  analyticsKey,
  basePath,
  gaEventName,
  privacyOptOut,
  routePattern,
  umamiHostAllowed,
} from './analytics.model';
import { Consent, ConsentStore } from './consent.store';
import { GA_RELAY_URL, GaBatch, GaBatcher, landingAttribution } from './ga';
import { UmamiHit, sendUmami, umamiBody } from './umami';

/** What the senders read from the browser; a token so tests can stand in for the page's host and signals. */
export interface AnalyticsEnv {
  location: Pick<Location, 'hostname' | 'pathname' | 'origin' | 'search'>;
  baseUri: string;
  referrer: string;
  navigator: Pick<Navigator, 'doNotTrack' | 'language'> & { globalPrivacyControl?: unknown };
  screen: string;
  fetch: typeof fetch;
  sessionStorage: Pick<Storage, 'getItem' | 'setItem'> | null;
}

export const ANALYTICS_ENV = new InjectionToken<AnalyticsEnv>('ANALYTICS_ENV', {
  providedIn: 'root',
  factory: () => {
    const doc = inject(DOCUMENT);
    const win = doc.defaultView!;
    let storage: Storage | null;
    try {
      storage = win.sessionStorage;
    } catch {
      storage = null; // blocked storage (privacy modes)
    }
    return {
      location: win.location,
      baseUri: doc.baseURI,
      referrer: doc.referrer,
      navigator: win.navigator,
      screen: `${win.screen.width}x${win.screen.height}`,
      fetch: win.fetch.bind(win),
      sessionStorage: storage,
    };
  },
});

/** Hits waiting for /health's config at most; a page that never gets it sends nothing. */
const MAX_PENDING = 20;

/**
 * ADR-0034 §2: Umami (cookieless, every visitor, our own sender) and GA4 (signed-in, after consent, through the API).
 * Page views go out when the route pattern changes, never on grid interactions; named events come from the closed
 * list. Nothing goes out with Do-Not-Track or GPC on, or before /health says which senders are configured, and with
 * no ids configured (local, compose, CI) nothing is sent at all.
 */
@Injectable({ providedIn: 'root' })
export class AnalyticsService {
  private readonly env = inject(ANALYTICS_ENV);
  private readonly auth = inject(AuthService);
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly store = inject(ConsentStore);
  private readonly config = inject(HealthService).analytics;

  /** Do-Not-Track or GPC: every sender is off and the banner never shows. */
  readonly optedOut = privacyOptOut(this.env.navigator);
  readonly consent = this.store.consent;
  /** GA is configured on the server and the browser hasn't opted out: the choice is worth offering. */
  readonly gaAvailable = computed(() => !this.optedOut && this.config()?.gaEnabled === true);
  /** The banner: signed in, GA available, and no answer yet. */
  readonly bannerVisible = computed(
    () => this.gaAvailable() && !!this.auth.me() && this.consent() === null,
  );
  private readonly gaOn = computed(
    () => this.gaAvailable() && !!this.auth.me() && this.consent() === 'granted',
  );
  private readonly key = computed(() => analyticsKey(this.auth.me()?.analyticsKey));

  private readonly base = basePath(this.env.baseUri);
  private readonly ga = new GaBatcher(
    {
      post: (batch, keepalive) => this.postGa(batch, keepalive),
      clientId: () => this.store.clientId(),
      now: () => Date.now(),
      storage: this.env.sessionStorage,
      setTimer: (fn, ms) => setTimeout(fn, ms),
      clearTimer: (h) => clearTimeout(h as ReturnType<typeof setTimeout>),
    },
    landingAttribution(this.env.referrer, this.env.location.origin, this.env.location.search),
  );
  private pending: (() => void)[] = [];
  private page: { pattern: string; title: string } | null = null;

  constructor() {
    this.router.events
      .pipe(
        filter((e) => e instanceof NavigationEnd),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe(() => this.navigated());
    // /health answered: send what waited for it (or drop it, if nothing is configured).
    effect(() => {
      if (this.config() === undefined) return;
      untracked(() => {
        const waiting = this.pending;
        this.pending = [];
        for (const send of waiting) send();
      });
    });
    // Signed out, consent withdrawn or GA off: drop the unsent batch.
    effect(() => {
      if (!this.gaOn()) untracked(() => this.ga.clear());
    });
    const flushOnHide = () => this.ga.flush(true);
    const doc = inject(DOCUMENT);
    const onVisibility = () => doc.visibilityState === 'hidden' && flushOnHide();
    doc.defaultView?.addEventListener('pagehide', flushOnHide);
    doc.addEventListener('visibilitychange', onVisibility);
    this.destroyRef.onDestroy(() => {
      doc.defaultView?.removeEventListener('pagehide', flushOnHide);
      doc.removeEventListener('visibilitychange', onVisibility);
    });
  }

  /** A named event from the closed list. Event data is enumerations and counts only, never free text or ids. */
  track(event: AnalyticsEvent, data?: Record<string, string | number | boolean>): void {
    const hit = this.hit(event, data);
    this.whenConfigured(() => {
      this.umami(hit);
      if (this.gaOn()) this.ga.add(gaEventName(event), data ? stringify(data) : {});
    });
  }

  /** Before sign-out: send what's queued while the session can still authenticate it. */
  flush(): void {
    this.ga.flush(true);
  }

  /** The banner's or the privacy page's answer. Allow counts the page the user is on. */
  setConsent(consent: Consent): void {
    this.store.set(consent);
    if (consent === 'granted' && this.page && this.gaOn()) this.gaPageView(this.page);
  }

  private navigated(): void {
    const page = routePattern(this.router.routerState.snapshot.root);
    if (page.pattern === this.page?.pattern) return;
    this.page = page;
    const hit = this.hit(undefined);
    this.whenConfigured(() => {
      this.umami(hit);
      if (this.gaOn()) this.gaPageView(page);
    });
  }

  private gaPageView(page: { pattern: string; title: string }): void {
    this.ga.add('page_view', {
      page_location: this.env.location.origin + this.base + page.pattern,
      page_title: page.title,
    });
  }

  /** The Umami hit as of now (route and identity), minus the website id, which /health may not have given yet. */
  private hit(
    name: AnalyticsEvent | undefined,
    data?: Record<string, string | number | boolean>,
  ): Omit<UmamiHit, 'website'> {
    return {
      hostname: this.env.location.hostname,
      url: this.base + (this.page?.pattern ?? '/'),
      title: this.page?.title ?? '',
      id: this.key(),
      ...(name ? { name } : {}),
      ...(data ? { data } : {}),
    };
  }

  private whenConfigured(send: () => void): void {
    if (this.optedOut) return;
    if (this.config() !== undefined) send();
    else if (this.pending.length < MAX_PENDING) this.pending = [...this.pending, send];
  }

  private umami(hit: Omit<UmamiHit, 'website'>): void {
    const website = this.config()?.umamiWebsiteId;
    if (!website || !umamiHostAllowed(this.env.location)) return;
    sendUmami(
      umamiBody(
        { ...hit, website },
        { language: this.env.navigator.language, screen: this.env.screen },
      ),
      this.env.fetch,
    );
  }

  /** Signed in only: the API takes GA batches from a session, and adds the key as `user_id` itself. */
  private postGa(batch: GaBatch, keepalive: boolean): void {
    if (!this.auth.me()) return;
    this.http
      .post<void>(GA_RELAY_URL, batch, { keepalive })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({ error: () => undefined });
  }
}

function stringify(
  data: Record<string, string | number | boolean>,
): Record<string, string | number> {
  return Object.fromEntries(
    Object.entries(data).map(([k, v]) => [k, typeof v === 'boolean' ? String(v) : v]),
  );
}
