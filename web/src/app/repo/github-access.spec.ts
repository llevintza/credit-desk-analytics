import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  consumeCallbackFragment,
  destinationFor,
  getCheckError,
  getGitHubAccess,
  rememberFor,
  resetGitHubAccessForTests,
  startUrl,
} from './github-access';
import { repoConfig } from './repo-config';

const original = { ...repoConfig };
const requestUrl = 'https://github.com/me/intake/issues/new?template=access-request.yml';

function fakeLocation(hash: string) {
  return { hash, pathname: '/app/', search: '?x=1', replace: vi.fn() };
}

beforeEach(() => {
  repoConfig.repoUrl = 'https://github.com/labs/private-repo';
  repoConfig.repoAccessRequestUrl = requestUrl;
  repoConfig.githubAccessEnabled = true;
  resetGitHubAccessForTests();
  localStorage.clear();
});

afterEach(() => {
  Object.assign(repoConfig, original);
  resetGitHubAccessForTests();
  localStorage.clear();
  vi.useRealTimers();
});

describe('githubAccess: the callback fragment (ADR-0035)', () => {
  it('ignores any other fragment', () => {
    const location = fakeLocation('#/login');
    const history = { replaceState: vi.fn() };
    expect(consumeCallbackFragment(location, history)).toBe(false);
    expect(history.replaceState).not.toHaveBeenCalled();
    expect(location.replace).not.toHaveBeenCalled();
  });

