import { apiBase } from '../core/api-base';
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

declare const DESK_API_BASE_URL: string;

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

