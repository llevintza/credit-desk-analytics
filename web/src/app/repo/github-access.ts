import { repoConfig } from './repo-config';

/** ADR-0035: what GitHub said about this browser's visitor and the private repo, remembered for 7 days. */
export type GitHubAccessState = 'collaborator' | 'none' | 'requested' | 'invited';

export interface GitHubAccess {
  login: string;
  access: GitHubAccessState;
  issue?: number;
  expiresAt: number;
}

const storageKey = 'desk.githubAccess';
export const rememberFor = 7 * 24 * 60 * 60 * 1000;
const states: readonly string[] = ['collaborator', 'none', 'requested', 'invited'];

/** The API's gh_error values (ADR-0035); anything else reads as failed. */
const errorMessages: Readonly<Record<string, string>> = {
  denied: 'GitHub access check cancelled.',
  expired: 'The GitHub check expired or was started in another tab. Try again.',
  failed: "Couldn't check your GitHub access. Try again.",
};

/** On when the build turns it on and there is an intake form to send a visitor without access to. */
export const githubAccessEnabled = (): boolean =>
  repoConfig.githubAccessEnabled && repoConfig.repoAccessRequestUrl !== '';

function parse(raw: string | null): GitHubAccess | null {
  if (!raw) return null;
  try {
    const value = JSON.parse(raw) as Partial<GitHubAccess>;
    if (typeof value.login !== 'string' || !states.includes(value.access as string)) return null;
    if (typeof value.expiresAt !== 'number' || value.expiresAt <= Date.now()) return null;
    return {
      login: value.login,
      access: value.access as GitHubAccessState,
      issue: typeof value.issue === 'number' ? value.issue : undefined,
      expiresAt: value.expiresAt,
    };
  } catch {
    return null;
  }
}

function readStored(): string | null {
  try {
    return localStorage.getItem(storageKey);
  } catch {
    return null;
  }
}

function writeStored(value: GitHubAccess | null): void {
  try {
    if (value === null) localStorage.removeItem(storageKey);
    else localStorage.setItem(storageKey, JSON.stringify(value));
  } catch {
    // Memory only.
  }
}

let raw: string | null | undefined;
let current: GitHubAccess | null = null;
let checkError: string | null = null;
const listeners = new Set<() => void>();
const notify = (): void => {
  for (const listener of listeners) listener();
};

function load(next: string | null): void {
  raw = next;
  current = parse(next);
}

export function getGitHubAccess(): GitHubAccess | null {
  if (raw === undefined) load(readStored());
  if (current && current.expiresAt <= Date.now()) current = null;
  return current;
}

export function setGitHubAccess(value: GitHubAccess | null): void {
  writeStored(value);
  load(value === null ? null : JSON.stringify(value));
  checkError = null;
  notify();
}

export const forgetGitHubAccess = (): void => setGitHubAccess(null);

export const getCheckError = (): string | null => checkError;

function onStorage(event: StorageEvent): void {
  if (event.key !== storageKey && event.key !== null) return;
  load(event.newValue ?? readStored());
  notify();
}

export function subscribeGitHubAccess(listener: () => void): () => void {
  if (listeners.size === 0) window.addEventListener('storage', onStorage);
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0) window.removeEventListener('storage', onStorage);
  };
}

/** Where a click goes for a known answer. The API's check runs first for everything but a collaborator. */
export function destinationFor(access: GitHubAccess): string {
  switch (access.access) {
    case 'collaborator':
      return repoConfig.repoUrl;
    case 'invited':
      return `${repoConfig.repoUrl.replace(/\/+$/, '')}/invitations`;
    case 'requested':
      return issueUrl(access.issue) ?? repoConfig.repoAccessRequestUrl;
    case 'none':
      return repoConfig.repoAccessRequestUrl;
  }
}

function issueUrl(issue: number | undefined): string | null {
  if (issue === undefined) return null;
  try {
    const form = new URL(repoConfig.repoAccessRequestUrl);
    if (!form.pathname.endsWith('/issues/new')) return null;
    return new URL(`./${issue}`, `${form.origin}${form.pathname}`).toString();
  } catch {
    return null;
  }
}

/**
 * The API's sign-in route. `return` is the app's base URL (`<base href>`, e.g. `https://<pages host>/<repo>/`),
 * never the current route: GitHubAccess:ReturnUrls lists base URLs and Start matches them exactly. The SPA routes
 * on from the base once it has read the answer. `apiBase` is the API_BASE_URL token (ADR-0024), "" for same origin.
 * `selectAccount` (after "Not @login?") asks GitHub for its account picker instead of silently re-approving the
 * account that is signed in.
 */
export function startUrl(
  apiBase: string,
  { baseUri = document.baseURI, selectAccount = false }: { baseUri?: string; selectAccount?: boolean } = {},
): string {
  const page = new URL(baseUri);
  const back = `${page.origin}${page.pathname}`;
  const account = selectAccount ? '&account=select' : '';
  return `${apiBase}/api/repo-access/github/start?return=${encodeURIComponent(back)}${account}`;
}

/**
 * The API's callback lands here with the answer in the fragment. Called once at boot before the Angular
 * router claims the URL: stores the answer, strips the fragment and, for an answer, moves this tab on. Only when the
 * check is on (githubAccessEnabled); otherwise the fragment is left alone and the SPA boots as usual.
 */
export function consumeCallbackFragment(
  location: Pick<Location, 'hash' | 'pathname' | 'search' | 'replace'> = window.location,
  history: Pick<History, 'replaceState'> = window.history,
): boolean {
  // With the check off nothing could have started a round trip, so a gh_ fragment is a crafted link: ignore it
  // (it would otherwise skip the SPA boot and store a forged verdict).
  if (!githubAccessEnabled() || !/^#gh_(access|error)=/.test(location.hash)) return false;
  const params = new URLSearchParams(location.hash.slice(1));
  history.replaceState(null, '', `${location.pathname}${location.search}`);

  const access = params.get('gh_access');
  const login = params.get('gh_login');
  if (access === null || login === null || !states.includes(access)) {
    checkError = errorMessages[params.get('gh_error') ?? ''] ?? errorMessages['failed'];
    notify();
    return false;
  }

  const issue = Number(params.get('gh_issue'));
  const answer: GitHubAccess = {
    login,
    access: access as GitHubAccessState,
    issue: Number.isInteger(issue) && issue > 0 ? issue : undefined,
    expiresAt: Date.now() + rememberFor,
  };
  setGitHubAccess(answer);
  location.replace(destinationFor(answer));
  return true;
}

/** Tests only: forget the in-memory state between cases. */
export function resetGitHubAccessForTests(): void {
  raw = undefined;
  current = null;
  checkError = null;
}
