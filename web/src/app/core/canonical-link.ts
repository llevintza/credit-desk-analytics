import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationEnd, PRIMARY_OUTLET, Router } from '@angular/router';
import { filter } from 'rxjs';

/**
 * The preferred copy of every page (#684): the GitHub Pages site, where production users are (ADR-0024). The Render
 * host serves the same SPA, so its pages name this URL as canonical and search engines index one host only. On
 * Pages the link is self-referencing, as Google advises. `index.html` carries the root URL for crawlers that don't
 * run script; this keeps it in step with the route.
 */
export const CANONICAL_BASE = 'https://llevintza.github.io/credit-desk-analytics/';

/**
 * The canonical URL for a router URL: the Pages base plus the route's path. The query string, fragment, matrix
 * parameters and auxiliary outlets are dropped, so `/login?returnUrl=…` and `/login` consolidate to one URL.
 */
export function canonicalUrl(router: Router, url: string): string {
  const segments = router.parseUrl(url).root.children[PRIMARY_OUTLET]?.segments ?? [];
  return CANONICAL_BASE + segments.map((s) => encodeURIComponent(s.path)).join('/');
}

/** Keeps `<link rel="canonical">` in `<head>` pointing at the current route's Pages URL. */
@Injectable({ providedIn: 'root' })
export class CanonicalLinkService {
  private readonly doc = inject(DOCUMENT);
  private readonly router = inject(Router);

  constructor() {
    this.router.events
      .pipe(
        filter((e): e is NavigationEnd => e instanceof NavigationEnd),
        takeUntilDestroyed(inject(DestroyRef)),
      )
      .subscribe((e) => this.set(canonicalUrl(this.router, e.urlAfterRedirects)));
  }

  private set(href: string): void {
    let link = this.doc.head.querySelector<HTMLLinkElement>('link[rel="canonical"]');
    if (!link) {
      link = this.doc.createElement('link');
      link.rel = 'canonical';
      this.doc.head.appendChild(link);
    }
    if (link.getAttribute('href') !== href) link.setAttribute('href', href);
  }
}
