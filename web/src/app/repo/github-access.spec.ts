import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  consumeCallbackFragment,
  destinationFor,
  forgetGitHubAccess,
  getCheckError,
  getGitHubAccess,
  githubAccessEnabled,
  rememberFor,
  resetGitHubAccessForTests,
  setGitHubAccess,
  startUrl,
  subscribeGitHubAccess,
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
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  localStorage.clear();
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
    ['the build turns the check off', false, requestUrl],
    ['there is no intake form', true, ''],
  ] as const)('ignores a callback fragment when %s', (_, enabled, form) => {
    repoConfig.githubAccessEnabled = enabled;
    repoConfig.repoAccessRequestUrl = form;
    const location = fakeLocation('#gh_access=collaborator&gh_login=mallory');
    const history = { replaceState: vi.fn() };

    expect(consumeCallbackFragment(location, history)).toBe(false);

    expect(history.replaceState).not.toHaveBeenCalled();
    expect(location.replace).not.toHaveBeenCalled();
    expect(getGitHubAccess()).toBeNull();
    expect(localStorage.getItem('desk.githubAccess')).toBeNull();
  });

  it.each([
    ['collaborator', '', 'https://github.com/labs/private-repo'],
    ['none', '', requestUrl],
    ['requested', '&gh_issue=12', 'https://github.com/me/intake/issues/12'],
    ['invited', '&gh_issue=3', 'https://github.com/labs/private-repo/invitations'],
  ] as const)(
    'stores %s for 7 days, strips the fragment and moves on',
    (access, extra, destination) => {
      vi.useFakeTimers({ now: 1_000_000 });
      const location = fakeLocation(`#gh_access=${access}&gh_login=ada${extra}`);
      const history = { replaceState: vi.fn() };

      expect(consumeCallbackFragment(location, history)).toBe(true);

      expect(history.replaceState).toHaveBeenCalledWith(null, '', '/app/?x=1');
      expect(location.replace).toHaveBeenCalledWith(destination);
      expect(getGitHubAccess()).toMatchObject({
        login: 'ada',
        access,
        expiresAt: 1_000_000 + rememberFor,
      });
      expect(JSON.parse(localStorage.getItem('desk.githubAccess')!)).toMatchObject({
        login: 'ada',
        access,
      });
    },
  );

  it.each([
    ['#gh_error=denied', 'GitHub access check cancelled.'],
    ['#gh_error=failed', "Couldn't check your GitHub access. Try again."],
    ['#gh_error=expired', 'The GitHub check expired or was started in another tab. Try again.'],
    ['#gh_error=whatever', "Couldn't check your GitHub access. Try again."],
    ['#gh_access=admin&gh_login=ada', "Couldn't check your GitHub access. Try again."],
  ])('stays on the page with a message for %s', (hash, message) => {
    const location = fakeLocation(hash);
    const history = { replaceState: vi.fn() };

    expect(consumeCallbackFragment(location, history)).toBe(false);

    expect(history.replaceState).toHaveBeenCalledWith(null, '', '/app/?x=1');
    expect(location.replace).not.toHaveBeenCalled();
    expect(getCheckError()).toBe(message);
    expect(getGitHubAccess()).toBeNull();
  });
});

describe('githubAccess: destinations and the start URL', () => {
  it('falls back to the intake form for a request when the form is not an issues/new URL', () => {
    repoConfig.repoAccessRequestUrl = 'https://example.com/request';
    expect(destinationFor({ login: 'ada', access: 'requested', issue: 4, expiresAt: 0 })).toBe(
      'https://example.com/request',
    );
  });

  it('falls back to the intake form when a requested answer has no issue number', () => {
    expect(destinationFor({ login: 'ada', access: 'requested', expiresAt: 0 })).toBe(requestUrl);
  });

  it('falls back when the intake form URL is not absolute', () => {
    repoConfig.repoAccessRequestUrl = 'not a url';
    expect(destinationFor({ login: 'ada', access: 'requested', issue: 4, expiresAt: 0 })).toBe(
      'not a url',
    );
  });

  it('strips trailing slashes before the invitations path', () => {
    repoConfig.repoUrl = 'https://github.com/labs/private-repo///';
    expect(destinationFor({ login: 'ada', access: 'invited', issue: 3, expiresAt: 0 })).toBe(
      'https://github.com/labs/private-repo/invitations',
    );
  });

  it('prefixes the configured API origin', () => {
    expect(startUrl('https://api.example', { baseUri: 'https://web.example/app/' })).toBe(
      'https://api.example/api/repo-access/github/start?return=https%3A%2F%2Fweb.example%2Fapp%2F',
    );
  });

  it('asks for the account picker after Not @login?', () => {
    expect(startUrl('', { baseUri: 'https://web.example/app/', selectAccount: true })).toBe(
      '/api/repo-access/github/start?return=https%3A%2F%2Fweb.example%2Fapp%2F&account=select',
    );
  });

  it('sends the base URL, without route, query or fragment, as the return URL', () => {
    expect(startUrl('', { baseUri: 'https://web.example/app/?x=1#y' })).toBe(
      '/api/repo-access/github/start?return=https%3A%2F%2Fweb.example%2Fapp%2F',
    );
  });

  it('returns to the <base href> even when the visitor is on a deep route', () => {
    const base = document.createElement('base');
    base.href = '/credit-desk-analytics/';
    document.head.appendChild(base);
    window.history.pushState(null, '', '/credit-desk-analytics/positions');
    try {
      const back = new URL(startUrl('https://api.example')).searchParams.get('return');
      expect(back).toBe(`${window.location.origin}/credit-desk-analytics/`);
    } finally {
      base.remove();
      window.history.pushState(null, '', '/');
    }
  });

  it('ignores a stored value that is malformed', () => {
    localStorage.setItem('desk.githubAccess', '{"login":1}');
    expect(getGitHubAccess()).toBeNull();
  });

  it('ignores a stored value that is not JSON', () => {
    localStorage.setItem('desk.githubAccess', '{');
    expect(getGitHubAccess()).toBeNull();
  });

  it('ignores an expired stored value', () => {
    vi.useFakeTimers({ now: 5_000 });
    localStorage.setItem(
      'desk.githubAccess',
      JSON.stringify({ login: 'ada', access: 'collaborator', expiresAt: 4_000 }),
    );
    expect(getGitHubAccess()).toBeNull();
  });

  it('clears an answer that expires while the page is open', () => {
    vi.useFakeTimers({ now: 1_000 });
    setGitHubAccess({ login: 'ada', access: 'none', expiresAt: 2_000 });
    expect(getGitHubAccess()?.access).toBe('none');
    vi.setSystemTime(3_000);
    expect(getGitHubAccess()).toBeNull();
  });

  it('forget clears storage and memory', () => {
    setGitHubAccess({ login: 'ada', access: 'collaborator', expiresAt: Date.now() + 60_000 });
    forgetGitHubAccess();
    expect(getGitHubAccess()).toBeNull();
    expect(localStorage.getItem('desk.githubAccess')).toBeNull();
  });
});

describe('githubAccess: enablement and storage listeners', () => {
  it.each([
    [true, requestUrl, true],
    [true, '', false],
    [false, requestUrl, false],
  ] as const)('githubAccessEnabled(%s, %s) → %s', (flag, url, expected) => {
    repoConfig.githubAccessEnabled = flag;
    repoConfig.repoAccessRequestUrl = url;
    expect(githubAccessEnabled()).toBe(expected);
  });

  it('survives a localStorage that throws on read and write', () => {
    const boom = () => {
      throw new Error('blocked');
    };
    vi.stubGlobal('localStorage', {
      getItem: boom,
      setItem: boom,
      removeItem: boom,
      clear: boom,
    });
    expect(getGitHubAccess()).toBeNull();
    expect(() =>
      setGitHubAccess({ login: 'ada', access: 'none', expiresAt: Date.now() + 60_000 }),
    ).not.toThrow();
    expect(getGitHubAccess()?.login).toBe('ada');
  });

  it('notifies subscribers and removes the storage listener when the last one unsubscribes', () => {
    const add = vi.spyOn(window, 'addEventListener');
    const remove = vi.spyOn(window, 'removeEventListener');
    const first = vi.fn();
    const second = vi.fn();

    const stopFirst = subscribeGitHubAccess(first);
    expect(add).toHaveBeenCalledWith('storage', expect.any(Function));
    const stopSecond = subscribeGitHubAccess(second);

    setGitHubAccess({ login: 'ada', access: 'none', expiresAt: Date.now() + 60_000 });
    expect(first).toHaveBeenCalled();
    expect(second).toHaveBeenCalled();

    stopFirst();
    expect(remove).not.toHaveBeenCalled();
    stopSecond();
    expect(remove).toHaveBeenCalledWith('storage', expect.any(Function));
  });

  it('reloads from storage when another tab writes a new answer', () => {
    setGitHubAccess({ login: 'ada', access: 'collaborator', expiresAt: Date.now() + 60_000 });
    const listener = vi.fn();
    const stop = subscribeGitHubAccess(listener);
    const next = JSON.stringify({
      login: 'grace',
      access: 'none',
      expiresAt: Date.now() + 60_000,
    });
    localStorage.setItem('desk.githubAccess', next);
    window.dispatchEvent(new StorageEvent('storage', { key: 'desk.githubAccess', newValue: next }));
    expect(getGitHubAccess()).toMatchObject({ login: 'grace', access: 'none' });
    expect(listener).toHaveBeenCalled();
    stop();
  });

  it('ignores storage events for other keys', () => {
    setGitHubAccess({ login: 'ada', access: 'collaborator', expiresAt: Date.now() + 60_000 });
    const listener = vi.fn();
    const stop = subscribeGitHubAccess(listener);
    window.dispatchEvent(new StorageEvent('storage', { key: 'other', newValue: 'x' }));
    expect(listener).not.toHaveBeenCalled();
    expect(getGitHubAccess()?.login).toBe('ada');
    stop();
  });

  it('reloads when a storage event clears every key', () => {
    setGitHubAccess({ login: 'ada', access: 'collaborator', expiresAt: Date.now() + 60_000 });
    const listener = vi.fn();
    const stop = subscribeGitHubAccess(listener);
    localStorage.clear();
    window.dispatchEvent(new StorageEvent('storage', { key: null, newValue: null }));
    expect(getGitHubAccess()).toBeNull();
    expect(listener).toHaveBeenCalled();
    stop();
  });
});
