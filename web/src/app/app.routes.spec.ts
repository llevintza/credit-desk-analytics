import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { HttpClient } from '@angular/common/http';
import { Router } from '@angular/router';
import { routes } from './app.routes';
import { AuthService, adminGuard } from './core/auth.service';
import { appConfig } from './app.config';

describe('app routes and config', () => {
  it('puts every page behind the login and lazy-loads the grid', () => {
    expect(routes[0].path).toBe('login');
    const shell = routes[1];
    expect(shell.canActivate?.length).toBe(1);
    expect(shell.children?.map((c) => c.path)).toEqual(['', 'positions', 'funds', 'insights', 'deals', 'lab', 'usage', 'admin/access-monitor', 'admin/access-requests']);
    expect(shell.children?.find((c) => c.path === 'positions')?.loadComponent).toBeTypeOf('function');
    expect(shell.children?.find((c) => c.path === 'funds')?.loadComponent).toBeTypeOf('function');
    expect(shell.children?.find((c) => c.path === 'insights')?.loadComponent).toBeTypeOf('function');
    expect(shell.children?.find((c) => c.path === 'deals')?.loadComponent).toBeTypeOf('function');
    expect(shell.children?.find((c) => c.path === 'lab')?.loadComponent).toBeTypeOf('function');
    expect(shell.children?.find((c) => c.path === 'usage')?.canActivate?.length).toBe(1);
    expect(shell.children?.find((c) => c.path === 'usage')?.loadComponent).toBeTypeOf('function');
    // #541: the access-request queue is admin-only, behind the same guard as Usage.
    const requests = shell.children?.find((c) => c.path === 'admin/access-requests');
    expect(requests?.canActivate).toEqual([adminGuard]);
    expect(requests?.loadComponent).toBeTypeOf('function');
    // #649: the Access monitor is admin-only too.
    const monitor = shell.children?.find((c) => c.path === 'admin/access-monitor');
    expect(monitor?.canActivate).toEqual([adminGuard]);
  });

  it('registers zoneless change detection, router and http with the token interceptors', () => {
    TestBed.configureTestingModule({ providers: appConfig.providers });
    expect(TestBed.inject(Router)).toBeTruthy();
    expect(TestBed.inject(HttpClient)).toBeTruthy();
  });

  it('lazy routes resolve their components', async () => {
    for (const path of ['positions', 'funds', 'insights', 'deals', 'lab', 'usage', 'admin/access-monitor', 'admin/access-requests']) {
      const load = routes[1].children!.find((c) => c.path === path)!.loadComponent!;
      expect(await (load as () => Promise<unknown>)()).toBeTruthy();
    }
  });

  it('keeps a viewer out of /admin/access-requests and lets an admin in (#541)', async () => {
    @Component({ template: 'positions' })
    class Positions {}
    const entry = routes[1].children!.find((c) => c.path === 'admin/access-requests')!;
    const isAdmin = signal(false);
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ ...entry, loadComponent: undefined, component: Positions }, { path: 'positions', component: Positions }]),
        { provide: AuthService, useValue: { isAdmin } },
      ],
    });
    const harness = await RouterTestingHarness.create();
    const router = TestBed.inject(Router);

    await harness.navigateByUrl('/admin/access-requests');
    expect(router.url).toBe('/positions');

    isAdmin.set(true);
    await harness.navigateByUrl('/admin/access-requests');
    expect(router.url).toBe('/admin/access-requests');
  });
});
