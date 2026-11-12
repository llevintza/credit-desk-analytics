/**
 * ADR-0034 A1: our own Umami sender. No Umami script is loaded (ADR-0024, the #355 check); each page view or named
 * event is one POST to Umami's documented collection API. Only `connect-src` names the host.
 */
export const UMAMI_SEND_URL = 'https://gateway.umami.is/api/send';
/** Every payload carries this tag, so the shared website's overview can filter the app from the blog (D5). */
export const UMAMI_TAG = 'cda';

export interface UmamiHit {
  website: string;
  hostname: string;
  /** The app's base path plus the route pattern, never ids or a query string. */
  url: string;
  title: string;
  /** The pseudonymous key once signed in; never an email or a name. */
  id: string | null;
  /** A named event from the closed list; absent for a page view. */
  name?: string;
  data?: Record<string, string | number | boolean>;
}

export interface UmamiEnv {
  language: string;
  screen: string;
}

/** The request body Umami's `/api/send` takes. No referrer is sent. */
export function umamiBody(hit: UmamiHit, env: UmamiEnv): string {
  const payload: Record<string, unknown> = {
    website: hit.website,
    hostname: hit.hostname,
    url: hit.url,
    title: hit.title,
    language: env.language,
    screen: env.screen,
    tag: UMAMI_TAG,
  };
  if (hit.id) payload['id'] = hit.id;
  if (hit.name) payload['name'] = hit.name;
  if (hit.data) payload['data'] = hit.data;
  return JSON.stringify({ type: 'event', payload });
}

/**
 * Best effort: `keepalive` so a hit sent on the way out still leaves, no cookies, no referrer, and a failure is
 * dropped silently (analytics never breaks a page).
 */
export function sendUmami(body: string, fetcher: typeof fetch = fetch): void {
  fetcher(UMAMI_SEND_URL, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body,
    keepalive: true,
    credentials: 'omit',
    referrerPolicy: 'no-referrer',
  }).catch(() => undefined);
}
