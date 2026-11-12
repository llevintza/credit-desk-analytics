import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { CANONICAL_BASE, CanonicalLinkService, canonicalUrl } from './canonical-link';

@Component({ template: '' })
class Blank {}

const canonical = (): HTMLLinkElement[] => [...document.head.querySelectorAll<HTMLLinkElement>('link[rel="canonical"]')];

describe('canonical link (#684)', () => {
  beforeEach(() => {
    for (const l of canonical()) l.remove();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          { path: 'login', component: Blank },
          { path: 'privacy', component: Blank },
          { path: 'admin/access-monitor', component: Blank },
          { path: '', pathMatch: 'full', redirectTo: 'login' },
        ]),
      ],
    });
  });

  afterEach(() => {
    for (const l of canonical()) l.remove();
  });

  it('points at the Pages URL, with no query string, fragment, matrix params or aux outlets', () => {
    const router = TestBed.inject(Router);
    expect(CANONICAL_BASE).toBe('https://llevintza.github.io/credit-desk-analytics/');
    expect(canonicalUrl(router, '/')).toBe(CANONICAL_BASE);
    expect(canonicalUrl(router, '/privacy')).toBe(`${CANONICAL_BASE}privacy`);
    expect(canonicalUrl(router, '/login?returnUrl=%2Fdeals#top')).toBe(`${CANONICAL_BASE}login`);
    expect(canonicalUrl(router, '/admin/access-monitor;tab=2')).toBe(`${CANONICAL_BASE}admin/access-monitor`);
    expect(canonicalUrl(router, '/privacy(side:help)')).toBe(`${CANONICAL_BASE}privacy`);
    expect(canonicalUrl(router, '/a%20b')).toBe(`${CANONICAL_BASE}a%20b`);
  });

  it('updates the existing tag on each navigation, after redirects', async () => {
    const tag = document.createElement('link');
    tag.rel = 'canonical';
    tag.href = CANONICAL_BASE;
    document.head.appendChild(tag);
    TestBed.inject(CanonicalLinkService);
    const router = TestBed.inject(Router);

    await router.navigateByUrl('/privacy?x=1');
    expect(canonical()).toEqual([tag]);
    expect(tag.getAttribute('href')).toBe(`${CANONICAL_BASE}privacy`);

    await router.navigateByUrl('/');
    expect(tag.getAttribute('href')).toBe(`${CANONICAL_BASE}login`);

    // Same URL again: the attribute is left alone.
    const set = vi.spyOn(tag, 'setAttribute');
    await router.navigateByUrl('/login?returnUrl=%2Fdeals');
    expect(set).not.toHaveBeenCalled();
    expect(canonical()).toHaveLength(1);
  });

  it('adds the tag when index.html has none', async () => {
    TestBed.inject(CanonicalLinkService);
    await TestBed.inject(Router).navigateByUrl('/admin/access-monitor');
    expect(canonical().map((l) => l.getAttribute('href'))).toEqual([`${CANONICAL_BASE}admin/access-monitor`]);
  });
});
