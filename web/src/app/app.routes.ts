import { Routes } from '@angular/router';
import { adminGuard, authGuard } from './core/auth.service';
import { Login } from './login/login';
import { Shell } from './shell/shell';

export const routes: Routes = [
  { path: 'login', component: Login, title: 'Sign in · Credit Desk Analytics' },
  {
    path: '',
    component: Shell,
    canActivate: [authGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'positions' },
      // AG Grid lives in this lazy chunk: the initial bundle (login, shell) stays small (README §10).
      { path: 'positions', loadComponent: () => import('./positions/positions').then((m) => m.Positions), title: 'Positions · Credit Desk Analytics' },
      { path: 'funds', loadComponent: () => import('./funds/fund-performance').then((m) => m.FundPerformancePage), title: 'Fund Performance · Credit Desk Analytics' },
      { path: 'insights', loadComponent: () => import('./insights/insights-board').then((m) => m.InsightsBoard), title: 'Insights · Credit Desk Analytics' },
      { path: 'deals', loadComponent: () => import('./deals/deal-explorer').then((m) => m.DealExplorer), title: 'Deals · Credit Desk Analytics' },
      { path: 'lab', loadComponent: () => import('./lab/performance-lab').then((m) => m.PerformanceLab), title: 'Performance Lab · Credit Desk Analytics' },
      { path: 'usage', loadComponent: () => import('./usage/usage').then((m) => m.UsagePage), canActivate: [adminGuard], title: 'Usage · Credit Desk Analytics' },
      {
        path: 'admin/access-monitor',
        loadComponent: () => import('./admin/access-monitor/access-monitor').then((m) => m.AccessMonitorPage),
        canActivate: [adminGuard],
        title: 'Access monitor · Credit Desk Analytics',
      },
      {
        path: 'admin/access-requests',
        loadComponent: () => import('./admin/access-requests/access-requests').then((m) => m.AccessRequestsPage),
        canActivate: [adminGuard],
        title: 'Access requests · Credit Desk Analytics',
      },
    ],
  },
  // ADR-0034 §8: public, so the login page and the consent banner can both link to it. After the shell:
  // no shell child matches 'privacy', so the router moves on to this route without running the shell's guard.
  { path: 'privacy', loadComponent: () => import('./privacy/privacy').then((m) => m.Privacy), title: 'Privacy · Credit Desk Analytics' },
  { path: '**', redirectTo: '' },
];
