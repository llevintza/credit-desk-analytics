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

