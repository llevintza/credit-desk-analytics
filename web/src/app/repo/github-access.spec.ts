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

