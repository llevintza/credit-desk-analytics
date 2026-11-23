import { defineConfig, devices } from '@playwright/test';

/**
 * README §11 e2e: runs against the docker compose stack (BASE_URL, default http://localhost:8080), seeded,
 * with an account from Desk.UserAdmin in DESK_EMAIL / DESK_PASSWORD (never committed), and an admin account in
 * DESK_ADMIN_EMAIL / DESK_ADMIN_PASSWORD for the admin project's *.admin.spec.ts (#278).
 */
// The ADR-0009 and ADR-0028 (PERF) and ADR-0014 (DEMO_SESSION) measurement runs and the #697 RUM check are
// opt-in: without their variable they are not collected at all, so the default run reports 0 skipped (#210). The
// measurement specs keep their own test.skip guard as a backstop.
const optIn = [
  ...(process.env.PERF ? [] : ['**/perf.spec.ts', '**/perf-lab.spec.ts']),
  ...(process.env.DEMO_SESSION ? [] : ['**/demo-session.spec.ts']),
  // #697: the RUM spec needs a stack whose SPA was built with RUM_COLLECTOR_URL (a loopback URL the spec serves).
  ...(process.env.RUM_COLLECTOR_URL ? [] : ['**/rum.spec.ts']),
];

export default defineConfig({
  testDir: './tests',
  testIgnore: optIn,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  fullyParallel: false,
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  // secret-guard runs after html (reporters end in order) and fails the run if the password is in the report (#155).
  reporter: [['list'], ['html', { open: 'never', outputFolder: 'playwright-report' }], ['./reporters/secret-guard.ts']],
  use: {
    baseURL: process.env.BASE_URL ?? 'http://localhost:8080',
    viewport: { width: 1600, height: 900 },
    trace: 'retain-on-failure',
  },
  projects: [
    // The login enters the password without a recorded value, and records no trace either (#155).
    { name: 'setup', testMatch: /auth\.setup\.ts/, use: { trace: 'off' } },
    // The guard's own checks, next to it: no browser, no stack.
    { name: 'guard', testDir: './reporters' },
    { name: 'chromium', testIgnore: [...optIn, '**/*.admin.spec.ts'], use: { ...devices['Desktop Chrome'], viewport: { width: 1600, height: 900 }, storageState: '.auth/state.json' }, dependencies: ['setup'] },
    // The admin pages (#278), as the admin account. Its own setup and session files; same login rules as setup.
    { name: 'admin-setup', testMatch: /admin\.setup\.ts/, use: { trace: 'off' } },
    { name: 'admin', testMatch: /\.admin\.spec\.ts/, use: { ...devices['Desktop Chrome'], viewport: { width: 1600, height: 900 }, storageState: '.auth/admin-state.json' }, dependencies: ['admin-setup'] },
  ],
});
