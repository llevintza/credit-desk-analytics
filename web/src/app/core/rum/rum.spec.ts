import { ApplicationInitStatus, Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { API_BASE_URL } from '../api-base';
import type { FaroStart } from './rum.faro';
import { RUM_LOADER, RUM_SETTINGS, provideRum } from './rum';
import { DEFAULT_RUM_APP, RumSettings } from './rum.model';

@Component({ template: '' })
class Blank {}

const SETTINGS: RumSettings = {
  url: 'https://collector.example.test/collect/k',
  origin: 'https://collector.example.test',
  app: DEFAULT_RUM_APP,
};

describe('provideRum (#697)', () => {
  function setup(
    settings: RumSettings | null,
    loader: () => Promise<unknown>,
    apiBase = 'https://api.example.test',
  ) {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          { path: 'positions', component: Blank },
          { path: 'deals', component: Blank },
          { path: 'admin/access-requests', component: Blank },
        ]),
        provideRum(),
        { provide: RUM_SETTINGS, useValue: settings },
        { provide: RUM_LOADER, useValue: loader },
        { provide: API_BASE_URL, useValue: apiBase },
      ],
    });
    return TestBed.inject(ApplicationInitStatus).donePromise;
  }

  /** A loader that records what startFaro got and the views it was told about. */
  function recorder() {
    const seen: { start?: FaroStart; views: string[] } = { views: [] };
    const loader = vi.fn(async () => ({
      startFaro: (start: FaroStart) => {
        seen.start = start;
        return { setView: (name: string) => seen.views.push(name) };
      },
    }));
    return { seen, loader };
  }

  const settle = () => new Promise((r) => setTimeout(r));

  it('is a strict no-op when no collector is configured: nothing loaded, nothing followed', async () => {
    const { seen, loader } = recorder();
    await setup(null, loader);
    await TestBed.inject(Router).navigateByUrl('/deals');
    await settle();
    expect(loader).not.toHaveBeenCalled();
    expect(seen.views).toEqual([]);
  });

  it('reads the build-time defines, which are empty in tests', () => {
    TestBed.configureTestingModule({});
    expect(TestBed.inject(RUM_SETTINGS)).toBeNull();
  });

  it('loads the SDK with API-only trace targets and reports route templates as views', async () => {
    const { seen, loader } = recorder();
    await setup(SETTINGS, loader);
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/deals?id=42#row');
    await settle();

    expect(loader).toHaveBeenCalledTimes(1);
    expect(seen.start!.settings).toBe(SETTINGS);
    expect(seen.start!.propagateTo.map(String)).toEqual([
      String(/^https:\/\/api\.example\.test(?:[/?#]|$)/),
    ]);
    expect(seen.views.at(-1)).toBe('/deals');
    expect(seen.start!.pageUrl()).toBe(`${location.origin}/deals`);

    await router.navigateByUrl('/admin/access-requests?status=pending');
    expect(seen.views.at(-1)).toBe('/admin/access-requests');
    expect(seen.start!.pageUrl()).toBe(`${location.origin}/admin/access-requests`);
  });

  it('targets the page origin when the API is same-origin', async () => {
    const { seen, loader } = recorder();
    await setup(SETTINGS, loader, '');
    await settle();
    expect(seen.start!.propagateTo[0].test(`${location.origin}/api/me`)).toBe(true);
    expect(seen.start!.propagateTo[0].test('https://gateway.umami.is/api/send')).toBe(false);
  });

  it('never breaks the app when the SDK chunk fails to load', async () => {
    const loader = vi.fn(() => Promise.reject(new Error('blocked')));
    await setup(SETTINGS, loader);
    await TestBed.inject(Router).navigateByUrl('/positions');
    await settle();
    expect(loader).toHaveBeenCalledTimes(1);
  });

  it('loads the real SDK chunk by default', async () => {
    TestBed.configureTestingModule({});
    const m = await TestBed.inject(RUM_LOADER)();
    expect(typeof m.startFaro).toBe('function');
  });
});
