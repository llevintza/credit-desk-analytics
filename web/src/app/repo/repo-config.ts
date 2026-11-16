/**
 * Build-time repo-access settings (ADR-0035). Defaults keep the badge a plain "View on GitHub" link
 * until Pages / the Docker build turns the check on with a non-empty intake form URL.
 */
declare const DESK_REPO_URL: string;
declare const DESK_REPO_ACCESS_REQUEST_URL: string;
declare const DESK_GITHUB_ACCESS_ENABLED: string;

export interface RepoConfig {
  repoUrl: string;
  repoAccessRequestUrl: string;
  githubAccessEnabled: boolean;
}

/** Build defines are strings when present; missing (older builds / tests) become ''. */
export function defineString(value: string | undefined): string {
  return typeof value === 'string' ? value : '';
}

export function readRepoConfig(
  repoUrl: string = defineString(typeof DESK_REPO_URL !== 'undefined' ? DESK_REPO_URL : undefined),
  requestUrl: string = defineString(
    typeof DESK_REPO_ACCESS_REQUEST_URL !== 'undefined' ? DESK_REPO_ACCESS_REQUEST_URL : undefined,
  ),
  enabled: string = defineString(
    typeof DESK_GITHUB_ACCESS_ENABLED !== 'undefined' ? DESK_GITHUB_ACCESS_ENABLED : undefined,
  ),
): RepoConfig {
  return {
    repoUrl: repoUrl.trim(),
    repoAccessRequestUrl: requestUrl.trim(),
    githubAccessEnabled: enabled.trim() === 'true',
  };
}

/** Mutable so Vitest can set values without rebuilding; production reads build defines once at load. */
export const repoConfig: RepoConfig = readRepoConfig();
