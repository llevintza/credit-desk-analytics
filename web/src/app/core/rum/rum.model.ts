/**
 * Frontend RUM (#697, ADR-0037 "Frontend"): the pure parts, kept apart from the SDK so they test without it.
 * Settings from the build, the trace-header targets, and the scrubber every item passes before it leaves the tab.
 */

/** The service name the API's `service.namespace` pairs with (ADR-0037 §3), used when the build gives no app name. */
export const DEFAULT_RUM_APP = 'levisoft.creditdesk.web';

export interface RumSettings {
  /** The collector endpoint, as the Frontend Observability app gives it (it may carry the app key in its path). */
  url: string;
  /** `https://host[:port]`: what the CSP `connect-src` must name. */
  origin: string;
  app: string;
}

const LOOPBACK = new Set(['localhost', '127.0.0.1', '[::1]']);

/**
 * The build's collector URL and app name, or `null` (RUM off) when the URL is blank or unusable. https only, except a
 * loopback http collector for a local stack (the e2e fake collector). Never throws: a bad value turns RUM off.
 */
export function rumSettings(rawUrl: string, rawApp: string): RumSettings | null {
  const url = (rawUrl ?? '').trim();
  if (!url) return null;
  let parsed: URL;
  try {
    parsed = new URL(url);
  } catch {
    return null;
  }
  const secure =
    parsed.protocol === 'https:' || (parsed.protocol === 'http:' && LOOPBACK.has(parsed.hostname));
  if (!secure || parsed.username || parsed.password) return null;
  return { url, origin: parsed.origin, app: (rawApp ?? '').trim() || DEFAULT_RUM_APP };
}

/** `s` with every RegExp metacharacter escaped. */
export function escapeRegExp(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\/-]/g, '\\$&');
}

/**
 * The URLs that may carry `traceparent` (A-705-2): the API origin only, anchored at both ends of the origin so
 * `https://api.example.com.evil.test` and `https://evil.test/?https://api.example.com` never match. An empty API
 * base means the API is the page's own origin (the API-served copy, compose, e2e).
 */
export function propagationTargets(apiBase: string, pageOrigin: string): RegExp[] {
  const origin = apiBase || pageOrigin;
  return [new RegExp(`^${escapeRegExp(origin)}(?:[/?#]|$)`)];
}

/** One path segment that can carry an id or an address: any digit (unless it's a file name such as a chunk), or `@`. */
function identifying(segment: string): boolean {
  if (/@|%40/i.test(segment)) return true;
  return /\d/.test(segment) && !/\.[a-z][a-z0-9]{0,4}$/i.test(segment);
}

/**
 * A URL with the query string and fragment dropped and each identifying path segment replaced by `:id`
 * (`/api/deals/42?x=1#f` → `/api/deals/:id`). Absolute URLs keep their origin; relative ones stay relative.
 */
export function scrubUrl(url: string): string {
  const absolute = /^[a-z][a-z0-9+.-]*:\/\//i.test(url);
  let parsed: URL;
  try {
    parsed = new URL(url, 'http://relative.invalid');
  } catch {
    return url.replace(/[?#].*$/s, '');
  }
  const path = parsed.pathname
    .split('/')
    .map((s) => (identifying(s) ? ':id' : s))
    .join('/');
  return absolute ? parsed.origin + path : path;
}

const URL_IN_TEXT = /\bhttps?:\/\/[^\s"'<>()[\]{}]+/gi;
/** A root-relative path at the start of the text or after a space, quote, bracket or `=`: `GET /api/deals/42?x=1`. */
const PATH_IN_TEXT = /(^|[\s"'(=])(\/[^\s"'<>()[\]{}]*)/g;
const EMAIL = /[^\s@"'<>()[\]{},;:]+@[^\s@"'<>()[\]{},;:]+\.[a-z]{2,}/gi;

/** `scrubUrl`, with sentence punctuation after the URL (Angular's "… for <url>: 500 …") kept outside it. */
function scrubTrailing(u: string): string {
  const tail = /[:.,;!?]+$/.exec(u)?.[0] ?? '';
  return scrubUrl(u.slice(0, u.length - tail.length)) + tail;
}

/** Free text (an error message, a console line, a span attribute) with URLs and paths scrubbed, addresses removed. */
export function scrubText(text: string): string {
  return text
    .replace(URL_IN_TEXT, scrubTrailing)
    .replace(PATH_IN_TEXT, (_, lead: string, path: string) => lead + scrubTrailing(path))
    .replace(EMAIL, '[email]');
}

/**
 * Keys never exported, wherever they sit: who the visitor is, and the User-Agent (a fingerprint; ADR-0037 §5 drops
 * it from the API's spans too). Faro's own `user` meta is never set, but it's dropped here as well.
 */
export const DROPPED_KEYS = new Set([
  'user',
  'userAgent',
  'user_agent.original',
  'http.user_agent',
  'process.runtime.version', // Faro copies the User-Agent here
  'user.email',
  'user.id',
  'user.name',
  'user.full_name',
  'user.roles',
  'user.hash',
  'enduser.id',
  'client.address',
  'isSampled', // our own in-memory session flag, meaningless to the collector
]);

/** An OTLP attribute (`{ key, value }`), as the trace payload carries them. */
function isOtlpAttribute(v: unknown): v is { key: string } {
  return (
    typeof v === 'object' &&
    v !== null &&
    typeof (v as { key?: unknown }).key === 'string' &&
    'value' in v
  );
}

function walk(value: unknown): unknown {
  if (typeof value === 'string') return scrubText(value);
  if (Array.isArray(value)) {
    return value.filter((v) => !(isOtlpAttribute(v) && DROPPED_KEYS.has(v.key))).map(walk);
  }
  if (typeof value === 'object' && value !== null) {
    const out: Record<string, unknown> = {};
    for (const [k, v] of Object.entries(value)) {
      if (!DROPPED_KEYS.has(k)) out[k] = walk(v);
    }
    return out;
  }
  return value;
}

/** The parts of a Faro transport item the scrubber relies on. */
export interface RumItem {
  type: string;
  payload: unknown;
  meta: { page?: { url?: string; [k: string]: unknown }; [k: string]: unknown };
}

/**
 * Faro's `beforeSend`: a scrubbed copy of the item (the original is never changed), with the page URL replaced by the
 * route template (`pageUrl`), so neither an id, a query string nor a fragment from the address bar leaves the tab.
 */
export function scrubItem<T extends RumItem>(item: T, pageUrl: string): T {
  const out = walk(item) as T;
  if (out.meta?.page) out.meta.page = { ...out.meta.page, url: pageUrl };
  return out;
}

/** A random in-memory session id: 16 bytes of hex. Never stored, so each tab and each reload is a new session. */
export function newSessionId(
  random: (a: Uint8Array<ArrayBuffer>) => Uint8Array<ArrayBuffer> = (a) =>
    crypto.getRandomValues(a),
): string {
  return Array.from(random(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}
