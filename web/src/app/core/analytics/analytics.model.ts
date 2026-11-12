import { ActivatedRouteSnapshot } from '@angular/router';

/**
 * ADR-0034 §2: the runtime analytics configuration on `GET /health` (#648 adds it). Ids are never committed: with
 * none configured (local, compose, CI) nothing is sent.
 */
export interface AnalyticsConfig {
  umamiWebsiteId: string | null;
  gaEnabled: boolean;
}

/** Nothing configured: the state before #648's `/health` field exists, and on every local or CI stack. */
export const ANALYTICS_OFF: AnalyticsConfig = { umamiWebsiteId: null, gaEnabled: false };

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** The pseudonymous key as `GET /api/me` sends it: 16 lowercase hex characters (ADR-0034 §1). */
const KEY = /^[0-9a-f]{16}$/;

/** The `/health` field as sent, checked again here: anything malformed counts as unset. */
export function analyticsConfig(raw: unknown): AnalyticsConfig {
  if (typeof raw !== 'object' || raw === null) return ANALYTICS_OFF;
  const { umamiWebsiteId, gaEnabled } = raw as Record<string, unknown>;
  return {
    umamiWebsiteId:
      typeof umamiWebsiteId === 'string' && UUID.test(umamiWebsiteId)
        ? umamiWebsiteId.toLowerCase()
        : null,
    gaEnabled: gaEnabled === true,
  };
}

/** The key if it has the documented shape, else null: never anything that could be an email or a name. */
export function analyticsKey(raw: unknown): string | null {
  return typeof raw === 'string' && KEY.test(raw) ? raw : null;
}

/**
 * The closed list of named events (ADR-0034 §2, settled by #647). Umami gets them as written; GA gets them without
 * the `cda-` prefix and with underscores (GA event names allow only letters, digits and underscores).
 */
export const ANALYTICS_EVENTS = [
  'cda-login',
  'cda-logout',
  'cda-export-csv',
  'cda-preset-saved',
  'cda-request-demo',
] as const;
export type AnalyticsEvent = (typeof ANALYTICS_EVENTS)[number];

export function gaEventName(event: AnalyticsEvent): string {
  return event.slice('cda-'.length).replaceAll('-', '_');
}

/** Do-Not-Track or Global Privacy Control turns every sender off (ADR-0034 §2). */
export function privacyOptOut(
  nav: Pick<Navigator, 'doNotTrack'> & { globalPrivacyControl?: unknown },
): boolean {
  return nav.doNotTrack === '1' || nav.globalPrivacyControl === true;
}

/** The Render host serving the API and its copy of the SPA (ADR-0024). */
export const RENDER_HOST = 'credit-desk-analytics.onrender.com';
export const PAGES_HOST = 'llevintza.github.io';
export const PAGES_PATH = '/credit-desk-analytics/';

/**
 * Umami's shared website (D5): send only from the Render host, or from the Pages host under the app's own path, so
 * the blog's numbers never mix with the app's, and local, compose and CI runs never send.
 */
export function umamiHostAllowed(loc: Pick<Location, 'hostname' | 'pathname'>): boolean {
  return (
    loc.hostname === RENDER_HOST ||
    (loc.hostname === PAGES_HOST && loc.pathname.startsWith(PAGES_PATH))
  );
}

/** The app's base path without the trailing slash: "" on Render, "/credit-desk-analytics" on Pages. */
export function basePath(baseUri: string): string {
  return new URL(baseUri).pathname.replace(/\/+$/, '');
}

/**
 * The route **pattern** of the active route (`/deals/:id`), never ids or the query string, which can carry grid
 * filters; and the route's fixed title. Only a static string title counts, so a resolved title can't leak data.
 */
export function routePattern(root: ActivatedRouteSnapshot): { pattern: string; title: string } {
  const parts: string[] = [];
  let title = '';
  for (let r: ActivatedRouteSnapshot | null = root; r; r = r.firstChild) {
    const path = r.routeConfig?.path;
    if (path) parts.push(path);
    if (typeof r.routeConfig?.title === 'string') title = r.routeConfig.title;
  }
  return { pattern: `/${parts.join('/')}`, title };
}
