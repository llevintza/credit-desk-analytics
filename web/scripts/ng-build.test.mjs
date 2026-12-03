// node:test for ng-build.mjs (#697): RUM defines come from the environment only, validated, JSON-quoted.
import { spawnSync } from 'node:child_process';
import { join } from 'node:path';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rumDefines } from './ng-build.mjs';

const script = join(import.meta.dirname, 'ng-build.mjs');

test('no collector URL: no defines, so angular.json keeps RUM off', () => {
  assert.deepEqual(rumDefines({}), []);
  assert.deepEqual(rumDefines({ RUM_COLLECTOR_URL: '   ', RUM_APP_NAME: 'x' }), []);
});

test('a collector URL becomes JSON-quoted defines, with the app name (empty when unset)', () => {
  assert.deepEqual(
    rumDefines({
      RUM_COLLECTOR_URL: ' https://collector.example.test/collect/k ',
      RUM_APP_NAME: ' a.b-c_1 ',
    }),
    [
      '--define',
      'DESK_RUM_COLLECTOR_URL="https://collector.example.test/collect/k"',
      '--define',
      'DESK_RUM_APP_NAME="a.b-c_1"',
    ],
  );
  assert.deepEqual(
    rumDefines({ RUM_COLLECTOR_URL: 'http://localhost:4697/collect' }).at(-1),
    'DESK_RUM_APP_NAME=""',
  );
  assert.equal(rumDefines({ RUM_COLLECTOR_URL: 'http://127.0.0.1:4697/c' }).length, 4);
});

test('a malformed value fails the build', () => {
  assert.throws(() => rumDefines({ RUM_COLLECTOR_URL: 'not a url' }), /not a URL/);
  assert.throws(
    () => rumDefines({ RUM_COLLECTOR_URL: 'http://collector.example.test/c' }),
    /must be https/,
  );
  assert.throws(
    () => rumDefines({ RUM_COLLECTOR_URL: 'ftp://collector.example.test/c' }),
    /must be https/,
  );
  assert.throws(
    () => rumDefines({ RUM_COLLECTOR_URL: 'https://u:p@collector.example.test/c' }),
    /credentials/,
  );
  assert.throws(
    () => rumDefines({ RUM_COLLECTOR_URL: 'https://c.example.test/c', RUM_APP_NAME: 'a"b' }),
    /RUM_APP_NAME/,
  );
  assert.throws(
    () =>
      rumDefines({ RUM_COLLECTOR_URL: 'https://c.example.test/c', RUM_APP_NAME: 'x'.repeat(65) }),
    /RUM_APP_NAME/,
  );
});

test('the CLI exits 1 with the reason before ng runs', () => {
  const res = spawnSync(process.execPath, [script], {
    env: { ...process.env, RUM_COLLECTOR_URL: 'http://collector.example.test/c' },
    encoding: 'utf8',
  });
  assert.equal(res.status, 1);
  assert.match(res.stderr, /ng-build: RUM_COLLECTOR_URL must be https/);
});
