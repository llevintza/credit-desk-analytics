import { ActivatedRouteSnapshot } from '@angular/router';
import {
  ANALYTICS_EVENTS, ANALYTICS_OFF, analyticsConfig, analyticsKey, basePath, gaEventName, privacyOptOut, routePattern, umamiHostAllowed,
} from './analytics.model';

const ID = '3f9a2c10-1b2c-4d5e-8f90-a1b2c3d4e5f6';

describe('analytics model (ADR-0034)', () => {
  it('reads the /health config, treating anything malformed as unset', () => {
    expect(analyticsConfig(undefined)).toEqual(ANALYTICS_OFF);
    expect(analyticsConfig(null)).toEqual(ANALYTICS_OFF);
    expect(analyticsConfig('x')).toEqual(ANALYTICS_OFF);
    expect(analyticsConfig({ umamiWebsiteId: ID.toUpperCase(), gaEnabled: true })).toEqual({ umamiWebsiteId: ID, gaEnabled: true });
    expect(analyticsConfig({ umamiWebsiteId: 'not-a-uuid', gaEnabled: 'true' })).toEqual(ANALYTICS_OFF);
    expect(analyticsConfig({ umamiWebsiteId: 42 })).toEqual(ANALYTICS_OFF);
  });

  it('accepts only a 16-hex-character key, never anything like an email', () => {
    expect(analyticsKey('0123456789abcdef')).toBe('0123456789abcdef');
    expect(analyticsKey('someone@example.com')).toBeNull();
    expect(analyticsKey('0123456789ABCDEF')).toBeNull();
    expect(analyticsKey('0123456789abcdef0')).toBeNull();
    expect(analyticsKey(null)).toBeNull();
    expect(analyticsKey(undefined)).toBeNull();
  });

  it('prefixes every event cda- and maps it to a GA-legal name', () => {
    expect(ANALYTICS_EVENTS.every((e) => e.startsWith('cda-'))).toBe(true);
    expect(gaEventName('cda-export-csv')).toBe('export_csv');
    expect(gaEventName('cda-login')).toBe('login');
    for (const e of ANALYTICS_EVENTS) expect(gaEventName(e)).toMatch(/^[a-z_]+$/);
  });

  it('turns everything off for Do-Not-Track or GPC', () => {
    expect(privacyOptOut({ doNotTrack: '1' })).toBe(true);
    expect(privacyOptOut({ doNotTrack: null, globalPrivacyControl: true })).toBe(true);
    expect(privacyOptOut({ doNotTrack: '0', globalPrivacyControl: false })).toBe(false);
    expect(privacyOptOut({ doNotTrack: null })).toBe(false);
  });

  it('sends Umami only from the Render host or the Pages host under the app path', () => {
    expect(umamiHostAllowed({ hostname: 'credit-desk-analytics.onrender.com', pathname: '/positions' })).toBe(true);
    expect(umamiHostAllowed({ hostname: 'llevintza.github.io', pathname: '/credit-desk-analytics/positions' })).toBe(true);
    expect(umamiHostAllowed({ hostname: 'llevintza.github.io', pathname: '/' })).toBe(false); // the blog
    expect(umamiHostAllowed({ hostname: 'llevintza.github.io', pathname: '/credit-desk-analytics-other/' })).toBe(false);
    expect(umamiHostAllowed({ hostname: 'localhost', pathname: '/credit-desk-analytics/' })).toBe(false);
    expect(umamiHostAllowed({ hostname: 'evil.onrender.com', pathname: '/' })).toBe(false);
  });

  it('reads the base path from <base href>', () => {
    expect(basePath('https://llevintza.github.io/credit-desk-analytics/')).toBe('/credit-desk-analytics');
    expect(basePath('http://localhost:8080/')).toBe('');
  });

  it('reports the route pattern and static title, never ids', () => {
    const snap = (path: string | undefined, title: unknown, child: unknown = null) =>
      ({ routeConfig: path === undefined ? null : { path, title }, firstChild: child }) as unknown as ActivatedRouteSnapshot;
    const root = snap(undefined, undefined, snap('', undefined, snap('deals/:id', 'Deals · Credit Desk Analytics')));
    expect(routePattern(root)).toEqual({ pattern: '/deals/:id', title: 'Deals · Credit Desk Analytics' });
    expect(routePattern(snap(undefined, undefined, snap('login', () => 'resolved')))).toEqual({ pattern: '/login', title: '' });
    expect(routePattern(snap(undefined, undefined))).toEqual({ pattern: '/', title: '' });
  });
});
