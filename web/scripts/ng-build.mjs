#!/usr/bin/env node
// `ng build` with the RUM settings (#697) from the environment. Usage: node scripts/ng-build.mjs [ng build args…]
//
// RUM_COLLECTOR_URL (the Frontend Observability collector endpoint) and RUM_APP_NAME are build-time values, not
// secrets, but they stay out of git: angular.json defines both as "", so a build without them has RUM off. Set, they
// become --define DESK_RUM_COLLECTOR_URL / DESK_RUM_APP_NAME, JSON-quoted. One place validates them for every build
// that sets them: the Pages workflow (repository variables), the Docker image (build args, which Render fills from
// the service's env vars) and the e2e stack (a loopback fake collector). A malformed URL fails the build rather than
// shipping a bundle whose collector the CSP would refuse.
import { spawnSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';

const LOOPBACK = new Set(['localhost', '127.0.0.1', '[::1]']);

/**
 * The --define arguments for env, [] when RUM_COLLECTOR_URL is unset or blank. Throws on a value that isn't https
 * (or http on a loopback host), carries credentials, or isn't a URL; and on an app name outside [A-Za-z0-9._-].
 */
export function rumDefines(env) {
  const url = (env.RUM_COLLECTOR_URL ?? '').trim();
  if (!url) return [];
  let parsed;
  try {
    parsed = new URL(url);
  } catch {
    throw new Error(`RUM_COLLECTOR_URL is not a URL: '${url}'`);
  }
  const secure =
    parsed.protocol === 'https:' || (parsed.protocol === 'http:' && LOOPBACK.has(parsed.hostname));
  if (!secure)
    throw new Error(`RUM_COLLECTOR_URL must be https (http only on a loopback host): '${url}'`);
  if (parsed.username || parsed.password)
    throw new Error('RUM_COLLECTOR_URL must not carry credentials');
  const app = (env.RUM_APP_NAME ?? '').trim();
  if (app && !/^[A-Za-z0-9._-]{1,64}$/.test(app))
    throw new Error(`RUM_APP_NAME must match [A-Za-z0-9._-]{1,64}: '${app}'`);
  return [
    '--define',
    `DESK_RUM_COLLECTOR_URL=${JSON.stringify(url)}`,
    '--define',
    `DESK_RUM_APP_NAME=${JSON.stringify(app)}`,
  ];
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  let defines;
  try {
    defines = rumDefines(process.env);
  } catch (e) {
    console.error(`ng-build: ${e.message}`);
    process.exit(1);
  }
  console.log(
    defines.length
      ? 'ng-build: RUM on (RUM_COLLECTOR_URL set)'
      : 'ng-build: RUM off (no RUM_COLLECTOR_URL)',
  );
  const res = spawnSync('npx', ['ng', 'build', ...process.argv.slice(2), ...defines], {
    stdio: 'inherit',
  });
  process.exit(res.status ?? 1);
}
