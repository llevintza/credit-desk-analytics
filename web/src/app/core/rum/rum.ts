import {
  DOCUMENT,
  DestroyRef,
  EnvironmentProviders,
  InjectionToken,
  inject,
  provideAppInitializer,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router } from '@angular/router';
import { filter } from 'rxjs';
import { API_BASE_URL } from '../api-base';
import { basePath, routePattern } from '../analytics/analytics.model';
import type { FaroStart, RumHandle } from './rum.faro';
import { RumSettings, propagationTargets, rumSettings } from './rum.model';

/**
 * The collector URL and app name, set at build time like the API origin (ADR-0024):
 * `ng build --define 'DESK_RUM_COLLECTOR_URL="https://…"' --define 'DESK_RUM_APP_NAME="…"'`. angular.json defines both
 * as "", so local runs, unit tests, e2e and any build without them have RUM off.
 */
declare const DESK_RUM_COLLECTOR_URL: string;
declare const DESK_RUM_APP_NAME: string;

/** The build's RUM settings, or `null` (off). */
export const RUM_SETTINGS = new InjectionToken<RumSettings | null>('RUM_SETTINGS', {
  providedIn: 'root',
  factory: () => rumSettings(DESK_RUM_COLLECTOR_URL, DESK_RUM_APP_NAME),
});

/** Loads the SDK chunk; a token so tests can stand in for it. */
export const RUM_LOADER = new InjectionToken<
  () => Promise<{ startFaro(start: FaroStart): RumHandle }>
>('RUM_LOADER', { providedIn: 'root', factory: () => () => import('./rum.faro') });

/** RUM (#697): an app initializer that does nothing at all when no collector is configured. */
export function provideRum(): EnvironmentProviders {
  return provideAppInitializer(startRum);
}

/**
 * With a collector configured: follow the route template from the first navigation on, load the SDK without holding
 * up the first paint, then report each template as the view. With none: return before anything is injected, loaded
 * or subscribed.
 */
export function startRum(): void {
  const settings = inject(RUM_SETTINGS);
  if (!settings) return;
  const doc = inject(DOCUMENT);
  const router = inject(Router);
  const load = inject(RUM_LOADER);
  const apiBase = inject(API_BASE_URL);
  const pageOrigin = doc.defaultView?.location.origin ?? '';
  const base = pageOrigin + basePath(doc.baseURI);
  let pattern = '/';
  let rum: RumHandle | null = null;

  router.events
    .pipe(
      filter((e) => e instanceof NavigationEnd),
      takeUntilDestroyed(inject(DestroyRef)),
    )
    .subscribe(() => {
      pattern = routePattern(router.routerState.snapshot.root).pattern;
      rum?.setView(pattern);
    });

  load()
    .then((m) => {
      rum = m.startFaro({
        settings,
        propagateTo: propagationTargets(apiBase, pageOrigin),
        pageUrl: () => base + pattern,
      });
      rum.setView(pattern);
    })
    // RUM never breaks the app: a blocked or failed chunk leaves it off.
    .catch(() => undefined);
}
