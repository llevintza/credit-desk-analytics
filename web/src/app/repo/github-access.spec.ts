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

  it.each([
    ['collaborator', '', 'https://github.com/labs/private-repo'],
    ['none', '', requestUrl],
    ['requested', '&gh_issue=12', 'https://github.com/me/intake/issues/12'],
    ['invited', '&gh_issue=3', 'https://github.com/labs/private-repo/invitations'],
  ] as const)('stores %s for 7 days, strips the fragment and moves on', (access, extra, destination) => {
    vi.useFakeTimers({ now: 1_000_000 });
    const location = fakeLocation(`#gh_access=${access}&gh_login=ada&gh_id=42${extra}`);
    const history = { replaceState: vi.fn() };

    expect(consumeCallbackFragment(location, history)).toBe(true);

    expect(history.replaceState).toHaveBeenCalledWith(null, '', '/app/?x=1');
    expect(location.replace).toHaveBeenCalledWith(destination);
    expect(getGitHubAccess()).toMatchObject({ login: 'ada', access, expiresAt: 1_000_000 + rememberFor });
    expect(JSON.parse(localStorage.getItem('desk.githubAccess')!)).toMatchObject({ login: 'ada', access });
  });

  it.each([
    ['#gh_error=denied', 'GitHub access check cancelled.'],
    ['#gh_error=failed', "Couldn't check your GitHub access. Try again."],
    ['#gh_access=admin&gh_login=ada', "Couldn't check your GitHub access. Try again."],
  ])('stays on the page with a message for %s', (hash, message) => {
    const location = fakeLocation(hash);
    const history = { replaceState: vi.fn() };

    expect(consumeCallbackFragment(location, history)).toBe(false);

